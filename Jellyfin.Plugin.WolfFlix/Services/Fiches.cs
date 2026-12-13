using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Un titre de filmographie à chercher sur le serveur.</summary>
public sealed class TitreCherche
{
    /// <summary>movie ou tv.</summary>
    public string Type { get; set; } = "movie";

    public string? Tmdb { get; set; }

    public string? Imdb { get; set; }

    public string? Titre { get; set; }

    public string? Original { get; set; }

    public int? Annee { get; set; }
}

/// <summary>
/// Aide aux fiches du thème :
/// - « mémo » : ce que le thème a déjà rassemblé pour une fiche (anecdotes, voix…) est gardé SUR LE SERVEUR,
///   30 jours, pour que la fiche s'ouvre tout de suite sur tous les appareils et pour tous les comptes ;
/// - titres possédés : un film ou une série d'une filmographie est-il sur le serveur (identifiant TMDB / IMDb,
///   sinon titre + année) ? Avec « vu » pour le compte qui demande ;
/// - personne Jellyfin par identifiant TMDB (le même acteur peut avoir un autre nom dans Jellyfin).
/// </summary>
public sealed class Fiches
{
    private const long TailleMax = 600_000;
    private readonly ILibraryManager _bibliotheque;
    private readonly IUserManager _utilisateurs;
    private readonly IUserDataManager _donnees;
    private readonly ILogger<Fiches> _log;
    private readonly object _verrouIndex = new();
    private (DateTime Quand, Dictionary<string, BaseItem> Ids, Dictionary<string, BaseItem> Titres)? _index;

    public Fiches(ILibraryManager bibliotheque, IUserManager utilisateurs, IUserDataManager donnees, ILogger<Fiches> log)
    {
        _bibliotheque = bibliotheque;
        _utilisateurs = utilisateurs;
        _donnees = donnees;
        _log = log;
        Task.Run(Nettoyer);
    }

    /* ---------- Mémo ---------- */

    private static string Dossier
    {
        get
        {
            var d = Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "wolfflix"), "memo");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    private static string Fichier(string cle)
        => Path.Combine(Dossier, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(cle))).ToLowerInvariant() + ".json");

    /// <summary>Mémos compressés (gzip) : 5 à 10 fois moins de place sur le disque.</summary>
    private static string FichierGz(string cle) => Fichier(cle) + ".gz";

    public string? LireMemo(string cle, TimeSpan duree)
    {
        try
        {
            var gz = FichierGz(cle);
            if (File.Exists(gz))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(gz) > duree)
                {
                    return null;
                }

                using var flux = File.OpenRead(gz);
                using var dez = new GZipStream(flux, CompressionMode.Decompress);
                using var lecteur = new StreamReader(dez, Encoding.UTF8);
                return lecteur.ReadToEnd();
            }

            var f = Fichier(cle);
            if (!File.Exists(f) || DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > duree)
            {
                return null;
            }

            return File.ReadAllText(f);
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "WolfFlix : mémo illisible");
            return null;
        }
    }

    public bool EcrireMemo(string cle, string json) => EcrireMemo(cle, json, TailleMax);

    public bool EcrireMemo(string cle, string json, long tailleMax)
    {
        if (json.Length > tailleMax)
        {
            return false;
        }

        try
        {
            using (JsonDocument.Parse(json))
            {
                // seulement du JSON valide
            }

            var f = FichierGz(cle);
            using (var flux = File.Create(f + ".tmp"))
            using (var gz = new GZipStream(flux, CompressionLevel.Fastest))
            {
                var octets = Encoding.UTF8.GetBytes(json);
                gz.Write(octets, 0, octets.Length);
            }

            File.Move(f + ".tmp", f, true);
            var ancien = Fichier(cle);
            if (File.Exists(ancien))
            {
                File.Delete(ancien);
            }

            return true;
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "WolfFlix : mémo refusé");
            return false;
        }
    }

    /// <summary>Ménage : mémos de plus de 60 jours.</summary>
    public void Nettoyer()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Dossier, "*.json").Concat(Directory.EnumerateFiles(Dossier, "*.gz")).Concat(Directory.EnumerateFiles(Dossier, "*.tmp")))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(60))
                {
                    File.Delete(f);
                }
            }
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "WolfFlix : ménage des mémos impossible");
        }
    }

    /* ---------- Statistiques des séries (classement des notes, séries sans fichier) ---------- */

    private (DateTime Quand, object Valeur)? _statsSeries;

    /// <summary>
    /// Moyenne des notes des épisodes (saisons 1 et plus, au moins 3 épisodes notés) de chaque série, et séries sans
    /// aucun épisode réel. Calculé ici en une fois (30 min) : le navigateur n'a plus à télécharger tous les épisodes.
    /// </summary>
    public object StatsSeries()
    {
        var deja = _statsSeries;
        if (deja.HasValue && DateTime.UtcNow - deja.Value.Quand < TimeSpan.FromMinutes(30))
        {
            return deja.Value.Valeur;
        }

        var parSerie = new Dictionary<Guid, (double Somme, int Notes, int Total)>();
        foreach (var i in _bibliotheque.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, Recursive = true, IsVirtualItem = false }))
        {
            if (i is not MediaBrowser.Controller.Entities.TV.Episode e || e.SeriesId == Guid.Empty)
            {
                continue;
            }

            parSerie.TryGetValue(e.SeriesId, out var x);
            x.Total++;
            if (e.CommunityRating > 0 && e.ParentIndexNumber > 0)
            {
                x.Somme += e.CommunityRating.Value;
                x.Notes++;
            }

            parSerie[e.SeriesId] = x;
        }

        var moy = new Dictionary<string, double[]>();
        foreach (var kv in parSerie.Where(kv => kv.Value.Notes >= 3))
        {
            moy[kv.Key.ToString("N")] = new[] { Math.Round(kv.Value.Somme / kv.Value.Notes, 3), kv.Value.Notes };
        }

        var vides = _bibliotheque.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, Recursive = true })
            .Where(s => !parSerie.ContainsKey(s.Id)).Select(s => s.Id.ToString("N")).ToList();
        var valeur = new { t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), moy, vides };
        _statsSeries = (DateTime.UtcNow, valeur);
        return valeur;
    }

    /* ---------- Titres possédés ---------- */

    private static string Norm(string? s) => WikiDoublage.Norm(s ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal);

    private (Dictionary<string, BaseItem> Ids, Dictionary<string, BaseItem> Titres) Index()
    {
        lock (_verrouIndex)
        {
            if (_index != null && DateTime.UtcNow - _index.Value.Quand < TimeSpan.FromMinutes(10))
            {
                return (_index.Value.Ids, _index.Value.Titres);
            }

            var ids = new Dictionary<string, BaseItem>(StringComparer.OrdinalIgnoreCase);
            var titres = new Dictionary<string, BaseItem>();
            foreach (var i in _bibliotheque.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, Recursive = true, IsVirtualItem = false }))
            {
                var type = i.GetBaseItemKind() == BaseItemKind.Series ? "tv" : "movie";
                if (i.TryGetProviderId(MetadataProvider.Tmdb, out var t) && !string.IsNullOrEmpty(t))
                {
                    ids.TryAdd(type + ":tmdb:" + t, i);
                }

                if (i.TryGetProviderId(MetadataProvider.Imdb, out var im) && !string.IsNullOrEmpty(im))
                {
                    ids.TryAdd("imdb:" + im, i);
                }

                if (i.ProductionYear is int an)
                {
                    foreach (var n in new[] { i.Name, i.OriginalTitle })
                    {
                        if (!string.IsNullOrEmpty(n))
                        {
                            titres.TryAdd(type + "|" + Norm(n) + "|" + an, i);
                        }
                    }
                }
            }

            _index = (DateTime.UtcNow, ids, titres);
            return (ids, titres);
        }
    }

    /// <summary>Pour chaque titre : l'élément du serveur (ou null), avec vu / avancement pour l'utilisateur.</summary>
    public List<object?> Possede(IReadOnlyList<TitreCherche> liste, Guid? utilisateur)
    {
        var (ids, titres) = Index();
        var u = utilisateur.HasValue ? _utilisateurs.GetUserById(utilisateur.Value) : null;
        var res = new List<object?>(liste.Count);
        foreach (var c in liste)
        {
            var type = c.Type == "tv" ? "tv" : "movie";
            BaseItem? i = null;
            if (!string.IsNullOrEmpty(c.Tmdb))
            {
                ids.TryGetValue(type + ":tmdb:" + c.Tmdb, out i);
            }

            if (i == null && !string.IsNullOrEmpty(c.Imdb))
            {
                ids.TryGetValue("imdb:" + c.Imdb, out i);
            }

            if (i == null && c.Annee.HasValue)
            {
                foreach (var n in new[] { c.Titre, c.Original })
                {
                    if (string.IsNullOrEmpty(n))
                    {
                        continue;
                    }

                    foreach (var d in new[] { 0, -1, 1 })
                    {
                        if (titres.TryGetValue(type + "|" + Norm(n) + "|" + (c.Annee.Value + d), out i))
                        {
                            break;
                        }
                    }

                    if (i != null)
                    {
                        break;
                    }
                }
            }

            if (i == null)
            {
                res.Add(null);
                continue;
            }

            var ud = u == null ? null : _donnees.GetUserData(u, i);
            var pc = ud != null && (i.RunTimeTicks ?? 0) > 0 ? Math.Round(100.0 * ud.PlaybackPositionTicks / i.RunTimeTicks!.Value) : 0;
            res.Add(new
            {
                id = i.Id.ToString("N"),
                vu = ud?.Played ?? false,
                pc,
                img = i.GetImageInfo(ImageType.Primary, 0) != null ? "1" : string.Empty
            });
        }

        return res;
    }

    /// <summary>Personne Jellyfin : par identifiant TMDB d'abord (le nom peut différer : « Ma Dong-seok » / « Don Lee »), sinon par nom.</summary>
    public BaseItem? Personne(string? tmdb, string? nom)
    {
        if (!string.IsNullOrEmpty(tmdb))
        {
            var p = _bibliotheque.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Person },
                HasAnyProviderId = new Dictionary<string, string> { [MetadataProvider.Tmdb.ToString()] = tmdb },
                Limit = 1
            }).FirstOrDefault();
            if (p != null)
            {
                return p;
            }
        }

        if (!string.IsNullOrWhiteSpace(nom))
        {
            try
            {
                return _bibliotheque.GetPerson(nom.Trim());
            }
            catch (Exception)
            {
                return null;
            }
        }

        return null;
    }
}
