# Shinflix Requests

Plugin Jellyfin 12 : un bouton « Demandes » dans l'en-tête pour rechercher, demander et suivre des films et séries
sur [Seerr](https://github.com/seerr-team/seerr) (ou Jellyseerr).

- Chaque demande est faite au nom du compte Seerr lié à l'utilisateur Jellyfin connecté : Seerr applique ses
  permissions, ses quotas et sa validation automatique.
- L'interface reprend le thème actif de Jellyfin (couleurs, arrondis, effet verre du thème Abyss).
- Fonctionne dans le navigateur, l'application Android et Jellyfin Media Player.
- Aucun fichier de Jellyfin n'est modifié : désactiver le plugin suffit à tout retirer.

## Installation

1. Tableau de bord > Extensions > Catalogues > ajouter :
   `https://raw.githubusercontent.com/ShinezeoGame/jellyfin-plugin-seerr-requests/main/manifest.json`
2. Installer **Seerr Requests** depuis le catalogue, puis redémarrer Jellyfin.
3. Paramètres du plugin : adresse de Seerr vue depuis le serveur Jellyfin et clé API Seerr (Paramètres > Général).
4. Importer dans Seerr les utilisateurs Jellyfin non liés (bouton « Importer » dans les paramètres du plugin).

## Compilation

```
cd Jellyfin.Plugin.SeerrRequests
dotnet build -c Release
```

SDK .NET 10, Jellyfin 12.0 ou plus récent.

## Licence

GPL-3.0
