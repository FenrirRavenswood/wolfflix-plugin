using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Ce qu'il faut savoir d'un titre pour le retrouver s'il change d'identifiant.</summary>
public sealed class MembreGarde
{
    public string Type { get; set; } = string.Empty;

    public string Nom { get; set; } = string.Empty;

    public int? Annee { get; set; }

    public Dictionary<string, string> Ids { get; set; } = new();

    public Dictionary<string, string> SerieIds { get; set; } = new();

    public string SerieNom { get; set; } = string.Empty;

    public int? Saison { get; set; }

    public int? Episode { get; set; }

    public string Chemin { get; set; } = string.Empty;

    /// <summary>Dernière fois qu'il était bien dans la collection.</summary>
    public DateTime Vu { get; set; }
}

public sealed class CollectionGardee
{
    public string Nom { get; set; } = string.Empty;

    /// <summary>Titres de la collection, par identifiant Jellyfin.</summary>
    public Dictionary<string, MembreGarde> Membres { get; set; } = new();

    /// <summary>Titres retirés exprès (bouton « Retirer » de Jellyfin ou de WolfFlix) : on ne les remet pas.</summary>
    public HashSet<string> Retires { get; set; } = new();

    /// <summary>Copie de l'ordre WolfFlix, pour le remettre s'il disparaît des métadonnées.</summary>
    public string Ordre { get; set; } = string.Empty;
}

public sealed class Reparation
{
    public DateTime Date { get; set; }

    public string Collection { get; set; } = string.Empty;

    public string CollectionId { get; set; } = string.Empty;

    public string Titre { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;
}

public sealed class DonneesGardien
{
    public DateTime DernierPassage { get; set; }

    public Dictionary<string, CollectionGardee> Collections { get; set; } = new();

    public List<Reparation> Journal { get; set; } = new();
}

/// <summary>
/// Gardien des sagas et des cycles.
/// Jellyfin relie une collection à ses titres par leur identifiant. Quand un fichier est remplacé
/// (réencodage, .mp4 → .mkv), renommé, déplacé, ou qu'une saison « virtuelle » est recréée à l'analyse,
/// le titre reçoit un nouvel identifiant et sort de la collection, et l'ordre WolfFlix ne le trouve plus.
/// Le gardien garde une fiche de chaque titre (identifiants TMDB / IMDb / TVDB, série, saison, épisode, chemin)
/// et, après chaque analyse de la bibliothèque, remet automatiquement le titre retrouvé à sa place.
/// Un titre retiré exprès (bouton « Retirer ») n'est jamais remis.
/// </summary>
public sealed class GardienCollections : IHostedService, IDisposable
{
    private const string Fichier = "gardien-collections.json";
    private const int AttenteMaxJours = 120;
    private static readonly string[] ExtensionsVideo = { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg", ".flv", ".ogm", ".divx" };
    private static readonly string[] Fournisseurs = { "Tmdb", "Imdb", "Tvdb" };

    private readonly ILibraryManager _bibliotheque;
    private readonly ICollectionManager _collections;
    private readonly ILogger<GardienCollections> _log;
    private readonly SemaphoreSlim _verrou = new(1, 1);
    private readonly object _donneesVerrou = new();
    private Timer? _minuterie;
    private DonneesGardien? _donnees;
    private bool _enReparation;

    public GardienCollections(ILibraryManager bibliotheque, ICollectionManager collections, ILogger<GardienCollections> log)
    {
        _bibliotheque = bibliotheque;
        _collections = collections;
        _log = log;
    }

    public bool EnCours { get; private set; }

    private static bool Actif => Plugin.Instance?.Configuration.GardienCollections != false;

    public DonneesGardien Donnees
    {
        get
        {
            lock (_donneesVerrou)
            {
                return _donnees ??= AVenir.Lire<DonneesGardien>(Fichier) ?? new DonneesGardien();
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _collections.ItemsAddedToCollection += Ajoutes;
        _collections.ItemsRemovedFromCollection += Retires;
        _bibliotheque.ItemAdded += NouvelElement;
        _minuterie = new Timer(_ => _ = Verifier(CancellationToken.None), null, TimeSpan.FromMinutes(3), Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _collections.ItemsAddedToCollection -= Ajoutes;
        _collections.ItemsRemovedFromCollection -= Retires;
        _bibliotheque.ItemAdded -= NouvelElement;
        _minuterie?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _minuterie?.Dispose();
        _verrou.Dispose();
    }

    /// <summary>Un fichier vient d'apparaître (réencodage, déplacement…) : on vérifie un peu plus tard, une seule fois.</summary>
    private void NouvelElement(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Movie or Series or Season or Episode or Video)
        {
            _minuterie?.Change(TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);
        }
    }

    private void Ajoutes(object? sender, CollectionModifiedEventArgs e)
    {
        try
        {
            lock (_donneesVerrou)
            {
                var c = Garde(e.Collection);
                foreach (var i in e.ItemsChanged)
                {
                    var id = i.Id.ToString("N");
                    c.Retires.Remove(id);
                    c.Membres[id] = Fiche(i);
                }

                Sauver();
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Gardien : ajout non noté");
        }
    }

    private void Retires(object? sender, CollectionModifiedEventArgs e)
    {
        if (_enReparation)
        {
            return;
        }

        try
        {
            lock (_donneesVerrou)
            {
                var c = Garde(e.Collection);
                foreach (var i in e.ItemsChanged)
                {
                    var id = i.Id.ToString("N");
                    c.Membres.Remove(id);
                    c.Retires.Add(id);
                }

                Sauver();
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Gardien : retrait non noté");
        }
    }

    private CollectionGardee Garde(BaseItem collection)
    {
        var d = Donnees;
        var cle = collection.Id.ToString("N");
        if (!d.Collections.TryGetValue(cle, out var c))
        {
            c = new CollectionGardee();
            d.Collections[cle] = c;
        }

        c.Nom = collection.Name ?? string.Empty;
        return c;
    }

    private void Sauver()
    {
        try
        {
            AVenir.Ecrire(Fichier, Donnees);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Gardien : sauvegarde impossible");
        }
    }

    private static Dictionary<string, string> IdsUtiles(BaseItem? i)
    {
        var d = new Dictionary<string, string>();
        if (i?.ProviderIds == null)
        {
            return d;
        }

        foreach (var f in Fournisseurs)
        {
            if (i.ProviderIds.TryGetValue(f, out var v) && !string.IsNullOrWhiteSpace(v))
            {
                d[f] = v;
            }
        }

        return d;
    }

    private static MembreGarde Fiche(BaseItem i)
    {
        var m = new MembreGarde
        {
            Type = i.GetType().Name,
            Nom = i.Name ?? string.Empty,
            Annee = i.ProductionYear,
            Ids = IdsUtiles(i),
            Chemin = i.Path ?? string.Empty,
            Vu = DateTime.UtcNow
        };
        switch (i)
        {
            case Season s:
                m.Saison = s.IndexNumber;
                m.SerieNom = s.SeriesName ?? string.Empty;
                m.SerieIds = IdsUtiles(s.Series);
                break;
            case Episode ep:
                m.Saison = ep.ParentIndexNumber;
                m.Episode = ep.IndexNumber;
                m.SerieNom = ep.SeriesName ?? string.Empty;
                m.SerieIds = IdsUtiles(ep.Series);
                break;
        }

        return m;
    }

    private static string Libelle(MembreGarde m)
        => (m.SerieNom.Length > 0 ? m.SerieNom + " — " : string.Empty) + m.Nom + (m.Annee is int a && m.SerieNom.Length == 0 ? " (" + a + ")" : string.Empty);

    /// <summary>Ordre WolfFlix enregistré dans les métadonnées de la collection (identifiants WolfFlix, sinon étiquette wfordre:).</summary>
    private static string LireOrdre(BaseItem b)
    {
        if (b.ProviderIds != null)
        {
            foreach (var k in new[] { "WolfFlix", "wolfflix" })
            {
                if (b.ProviderIds.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v))
                {
                    return v;
                }
            }
        }

        var tag = (b.Tags ?? Array.Empty<string>()).FirstOrDefault(t => t.StartsWith("wfordre:", StringComparison.Ordinal));
        return tag?.Substring(8) ?? string.Empty;
    }

    private static bool OrdreDansEtiquette(BaseItem b)
        => (b.ProviderIds == null || (!b.ProviderIds.ContainsKey("WolfFlix") && !b.ProviderIds.ContainsKey("wolfflix")))
           && (b.Tags ?? Array.Empty<string>()).Any(t => t.StartsWith("wfordre:", StringComparison.Ordinal));

    private static void EcrireOrdre(BaseItem b, string valeur, bool etiquette)
    {
        if (etiquette)
        {
            b.Tags = (b.Tags ?? Array.Empty<string>()).Where(t => !t.StartsWith("wfordre:", StringComparison.Ordinal)).Append("wfordre:" + valeur).ToArray();
        }
        else
        {
            b.ProviderIds ??= new Dictionary<string, string>();
            b.ProviderIds.Remove("wolfflix");
            b.ProviderIds["WolfFlix"] = valeur;
        }
    }

    private static List<string> IdsDeLOrdre(string ordre)
        => ordre.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(x => x.Length == 32 && Guid.TryParse(x, out _)).ToList();

    private BaseItem? ParFournisseur(BaseItemKind type, Dictionary<string, string> ids)
    {
        if (ids.Count == 0)
        {
            return null;
        }

        return _bibliotheque.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { type },
            HasAnyProviderId = new Dictionary<string, string>(ids),
            Recursive = true,
            IsVirtualItem = false
        }).FirstOrDefault();
    }

    /// <summary>Cherche la nouvelle version d'un titre sorti de la collection.</summary>
    private BaseItem? Retrouver(MembreGarde m, Guid ancien)
    {
        // 1. Le même identifiant est revenu (fichier remplacé au même endroit)
        var meme = _bibliotheque.GetItemById(ancien);
        if (meme != null && !meme.IsVirtualItem)
        {
            return meme;
        }

        // 2. Même nom de fichier, autre extension (réencodage .avi / .mp4 → .mkv)
        if (m.Chemin.Length > 0 && m.Type is "Movie" or "Video" or "Episode")
        {
            try
            {
                var dossier = Path.GetDirectoryName(m.Chemin);
                var nom = Path.GetFileNameWithoutExtension(m.Chemin);
                if (!string.IsNullOrEmpty(dossier) && Directory.Exists(dossier))
                {
                    foreach (var ext in ExtensionsVideo)
                    {
                        var p = Path.Combine(dossier, nom + ext);
                        if (!string.Equals(p, m.Chemin, StringComparison.Ordinal) && File.Exists(p))
                        {
                            var it = _bibliotheque.FindByPath(p, false);
                            if (it != null && it.GetType().Name == m.Type)
                            {
                                return it;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // dossier illisible : on passe aux identifiants
            }
        }

        // 3. Identifiants TMDB / IMDb / TVDB
        switch (m.Type)
        {
            case "Movie":
                return ParFournisseur(BaseItemKind.Movie, m.Ids);
            case "Series":
                return ParFournisseur(BaseItemKind.Series, m.Ids);
            case "Season":
            case "Episode":
                {
                    var serie = ParFournisseur(BaseItemKind.Series, m.SerieIds);
                    if (serie == null || m.Saison is not int s)
                    {
                        return m.Type == "Episode" ? ParFournisseur(BaseItemKind.Episode, m.Ids) : null;
                    }

                    if (m.Type == "Season")
                    {
                        return _bibliotheque.GetItemList(new InternalItemsQuery
                        {
                            IncludeItemTypes = new[] { BaseItemKind.Season },
                            ParentId = serie.Id,
                            IndexNumber = s,
                            IsVirtualItem = false
                        }).FirstOrDefault();
                    }

                    if (m.Episode is not int e)
                    {
                        return null;
                    }

                    return _bibliotheque.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { BaseItemKind.Episode },
                        AncestorIds = new[] { serie.Id },
                        ParentIndexNumber = s,
                        IndexNumber = e,
                        IsVirtualItem = false,
                        Recursive = true
                    }).FirstOrDefault();
                }

            default:
                return meme;
        }
    }

    /// <summary>Passe sur toutes les collections : note leur contenu et remet les titres perdus.</summary>
    public async Task Verifier(CancellationToken annulation)
    {
        if (!Actif || !await _verrou.WaitAsync(0, annulation).ConfigureAwait(false))
        {
            return;
        }

        EnCours = true;
        try
        {
            var boites = _bibliotheque.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.BoxSet },
                Recursive = true
            }).Select(b => b.Id).ToList();

            var existantes = new HashSet<string>();
            foreach (var idBoite in boites)
            {
                annulation.ThrowIfCancellationRequested();
                existantes.Add(idBoite.ToString("N"));
                try
                {
                    await VerifierUne(idBoite).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Gardien : collection {Id} non vérifiée", idBoite);
                }
            }

            lock (_donneesVerrou)
            {
                // Collections supprimées : on oublie (seulement si la liste a bien été lue)
                foreach (var k in Donnees.Collections.Keys.Where(k => existantes.Count > 0 && !existantes.Contains(k)).ToList())
                {
                    Donnees.Collections.Remove(k);
                }

                Donnees.DernierPassage = DateTime.UtcNow;
                Sauver();
            }
        }
        finally
        {
            EnCours = false;
            _verrou.Release();
        }
    }

    private async Task VerifierUne(Guid idBoite)
    {
        if (_bibliotheque.GetItemById(idBoite) is not BoxSet boite || !boite.LinkedChildrenLoaded)
        {
            return;
        }

        var presents = boite.GetLinkedChildren();
        var idsPresents = new HashSet<string>(presents.Select(p => p.Id.ToString("N")));
        var ordre = LireOrdre(boite);
        var etiquette = OrdreDansEtiquette(boite);

        CollectionGardee garde;
        Dictionary<string, MembreGarde> manquants;
        lock (_donneesVerrou)
        {
            garde = Garde(boite);

            // L'ordre WolfFlix a disparu des métadonnées (actualisation, éditeur…) : on remet la copie
            if (ordre.Length == 0 && garde.Ordre.Length > 0)
            {
                ordre = garde.Ordre;
            }

            manquants = garde.Membres.Where(kv => !idsPresents.Contains(kv.Key) && !garde.Retires.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        var remplacements = new Dictionary<string, string>();
        var aAjouter = new List<BaseItem>();
        var oublier = new List<string>();
        var notes = new List<Reparation>();

        foreach (var (ancien, m) in manquants)
        {
            if (!Guid.TryParse(ancien, out var g))
            {
                oublier.Add(ancien);
                continue;
            }

            var r = Retrouver(m, g);
            if (r == null)
            {
                // Pas (encore) retrouvé : fichier en cours de réencodage, disque débranché… on attend
                if ((DateTime.UtcNow - m.Vu).TotalDays > AttenteMaxJours)
                {
                    oublier.Add(ancien);
                }

                continue;
            }

            var nouveau = r.Id.ToString("N");
            if (nouveau != ancien)
            {
                remplacements[ancien] = nouveau;
                oublier.Add(ancien);
            }

            if (!idsPresents.Contains(nouveau) && aAjouter.All(x => x.Id != r.Id))
            {
                aAjouter.Add(r);
                notes.Add(new Reparation
                {
                    Date = DateTime.UtcNow,
                    Collection = boite.Name ?? string.Empty,
                    CollectionId = boite.Id.ToString("N"),
                    Titre = Libelle(m),
                    Detail = nouveau == ancien ? "remis dans la collection (Jellyfin l'avait retiré)" : "nouvelle version retrouvée (fichier remplacé, renommé ou déplacé)"
                });
            }
        }

        // Titres de l'ordre WolfFlix qui existent encore mais ne sont plus dans la collection
        foreach (var id in IdsDeLOrdre(ordre))
        {
            if (idsPresents.Contains(id) || manquants.ContainsKey(id) || remplacements.ContainsKey(id) || garde.Retires.Contains(id) || !Guid.TryParse(id, out var g))
            {
                continue;
            }

            var it = _bibliotheque.GetItemById(g);
            if (it != null && !it.IsVirtualItem && aAjouter.All(x => x.Id != it.Id))
            {
                aAjouter.Add(it);
                notes.Add(new Reparation
                {
                    Date = DateTime.UtcNow,
                    Collection = boite.Name ?? string.Empty,
                    CollectionId = boite.Id.ToString("N"),
                    Titre = it is Episode ep ? ep.SeriesName + " — " + ep.Name : it is Season sa ? sa.SeriesName + " — " + sa.Name : it.Name ?? string.Empty,
                    Detail = "remis à sa place dans l'ordre WolfFlix"
                });
            }
        }

        if (aAjouter.Count > 0)
        {
            _enReparation = true;
            try
            {
                await _collections.AddToCollectionAsync(boite.Id, aAjouter.Select(x => x.Id)).ConfigureAwait(false);
            }
            finally
            {
                _enReparation = false;
            }

            _log.LogInformation("Gardien WolfFlix : {N} titre(s) remis dans « {Collection} »", aAjouter.Count, boite.Name);
        }

        // Ordre : anciens identifiants remplacés par les nouveaux, doublons retirés
        var nouvelOrdre = ordre;
        if (ordre.Length > 0)
        {
            var vus = new HashSet<string>();
            nouvelOrdre = string.Join(',', ordre.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => remplacements.TryGetValue(x, out var n) ? n : x)
                .Where(x => x.StartsWith('~') || vus.Add(x)));
        }

        if (nouvelOrdre != LireOrdre(boite))
        {
            // Relire la collection : AddToCollectionAsync vient de l'enregistrer
            if (_bibliotheque.GetItemById(idBoite) is BoxSet frais && frais.LinkedChildrenLoaded)
            {
                EcrireOrdre(frais, nouvelOrdre, etiquette);
                await frais.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
            }
        }

        lock (_donneesVerrou)
        {
            foreach (var k in oublier)
            {
                garde.Membres.Remove(k);
            }

            foreach (var p in presents.Concat(aAjouter))
            {
                garde.Membres[p.Id.ToString("N")] = Fiche(p);
            }

            garde.Ordre = nouvelOrdre;
            if (notes.Count > 0)
            {
                Donnees.Journal.InsertRange(0, notes);
                if (Donnees.Journal.Count > 300)
                {
                    Donnees.Journal.RemoveRange(300, Donnees.Journal.Count - 300);
                }
            }
        }
    }
}
