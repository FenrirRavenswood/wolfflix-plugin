using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Resolvers;

namespace Jellyfin.Plugin.WolfFlix.Bibliotheque;

/// <summary>
/// Bibliothèques de livres : Jellyfin prend un dossier qui contient UN SEUL livre pour ce livre lui-même,
/// même quand ce dossier contient aussi des sous-dossiers (cycles, hors-séries…). Les sous-dossiers
/// disparaissent alors de la bibliothèque, et le livre prend l'affiche du dossier (folder.jpg de la saga)
/// au lieu de sa propre couverture. Ici, un tel dossier reste un dossier : chaque livre garde sa couverture.
/// </summary>
public class ResolveurLivres : ItemResolver<Folder>
{
    private static readonly string[] ExtensionsLivres = { ".azw", ".azw3", ".cb7", ".cbr", ".cbt", ".cbz", ".epub", ".mobi", ".pdf" };

    public override ResolverPriority Priority => ResolverPriority.Plugin;

    protected override Folder? Resolve(ItemResolveArgs args)
    {
        if (Plugin.Instance?.Configuration.DossiersDeLivres == false || !args.IsDirectory
            || args.GetCollectionType() != CollectionType.books || args.Parent == null || args.Parent is AggregateFolder || args.Parent.IsRoot)
        {
            return null;
        }

        var enfants = args.FileSystemChildren ?? Array.Empty<MediaBrowser.Model.IO.FileSystemMetadata>();
        int livres = 0;
        bool sousDossier = false;
        foreach (var f in enfants)
        {
            var nom = f.Name ?? string.Empty;
            if (nom.StartsWith('.'))
            {
                continue;
            }

            if (f.IsDirectory)
            {
                if (!string.Equals(nom, "metadata", StringComparison.OrdinalIgnoreCase) && !string.Equals(nom, "extrafanart", StringComparison.OrdinalIgnoreCase))
                {
                    sousDossier = true;
                }
            }
            else if (ExtensionsLivres.Contains(Path.GetExtension(nom), StringComparer.OrdinalIgnoreCase))
            {
                livres++;
            }
        }

        return livres == 1 && sousDossier ? new Folder() : null;
    }
}
