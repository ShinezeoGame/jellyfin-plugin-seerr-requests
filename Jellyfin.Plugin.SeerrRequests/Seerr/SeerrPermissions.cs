using System.Linq;

namespace Jellyfin.Plugin.SeerrRequests.Seerr;

/// <summary>
/// Permissions Seerr utilisées par le plugin (mêmes valeurs et mêmes règles que Seerr).
/// </summary>
public static class SeerrPermissions
{
    private const long Admin = 2;
    private const long ManageRequests = 16;
    private const long Request = 32;
    private const long AutoApprove = 128;
    private const long AutoApproveMovie = 256;
    private const long AutoApproveTv = 512;
    private const long RequestMovie = 262144;
    private const long RequestTv = 524288;

    /// <summary>
    /// Peut demander ce type de média.
    /// </summary>
    /// <param name="permissions">Masque Seerr.</param>
    /// <param name="tv">Série (sinon film).</param>
    /// <returns>Vrai si autorisé.</returns>
    public static bool CanRequest(long permissions, bool tv)
        => HasAny(permissions, Request, tv ? RequestTv : RequestMovie);

    /// <summary>
    /// Les demandes de ce type sont validées automatiquement.
    /// </summary>
    /// <param name="permissions">Masque Seerr.</param>
    /// <param name="tv">Série (sinon film).</param>
    /// <returns>Vrai si validation automatique.</returns>
    public static bool AutoApproves(long permissions, bool tv)
        => HasAny(permissions, AutoApprove, tv ? AutoApproveTv : AutoApproveMovie, ManageRequests);

    private static bool HasAny(long permissions, params long[] wanted)
        => (permissions & Admin) != 0 || wanted.Any(p => (permissions & p) != 0);
}
