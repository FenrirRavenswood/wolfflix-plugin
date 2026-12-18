using Jellyfin.Data.Enums;
using Jellyfin.Plugin.WolfFlix.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WolfFlix.Controllers;

/// <summary>Adresses utilisées par le thème WolfFlix (toutes demandent d'être connecté).</summary>
[ApiController]
[Route("WolfFlix")]
[Authorize]
public class WolfFlixController : ControllerBase
{
    private readonly NotesImdb _notes;
    private readonly Preparation _preparation;
    private readonly ILibraryManager _bibliotheque;
    private readonly AnalyseSousTitres _sousTitres;
    private readonly Avis _avis;
    private readonly IUserManager _utilisateurs;
    private readonly AVenir _aVenir;
    private readonly Suivi _suivi;
    private readonly Suggestions _suggestions;
    private readonly Sante _sante;
    private readonly Journal _journal;
    private readonly GardienCollections _gardien;
    private readonly IHttpClientFactory _http;
    private readonly PistesAudio _audio;
    private readonly ModificationFichiers _modif;
    private readonly Traduction _traduction;
    private readonly Allocine _allocine;
    private readonly WikiDoublage _wikiDoublage;
    private readonly Fiches _fiches;
    private readonly Generiques _generiques;
    private static readonly ConcurrentDictionary<string, (DateTime Quand, string Corps)> CacheWeb = new();
    private static readonly Regex CheminTmdb = new(@"^((movie|tv)/\d+/videos|tv/\d+/season/\d+/videos|find/(tt\d+|nm\d+|\d+)|(movie|tv)/\d+|(movie|tv)/\d+/(credits|aggregate_credits|images|keywords|external_ids|release_dates|content_ratings)|person/\d+|person/\d+/(combined_credits|images|external_ids)|search/(person|movie|tv))$", RegexOptions.Compiled);

    private static readonly Regex ParamTmdb = new(@"^[a-z_,\-]{1,120}$", RegexOptions.Compiled);

    public WolfFlixController(NotesImdb notes, ILibraryManager bibliotheque, AnalyseSousTitres sousTitres, Avis avis, IUserManager utilisateurs, AVenir aVenir, Suivi suivi, Suggestions suggestions, Sante sante, Journal journal, GardienCollections gardien, IHttpClientFactory http, PistesAudio audio, ModificationFichiers modif, Traduction traduction, Allocine allocine, Generiques generiques, WikiDoublage wikiDoublage, Fiches fiches, Preparation preparation)
    {
        _preparation = preparation;
        _fiches = fiches;
        _wikiDoublage = wikiDoublage;
        _traduction = traduction;
        _allocine = allocine;
        _generiques = generiques;
        _audio = audio;
        _modif = modif;
        _gardien = gardien;
        _http = http;
        _journal = journal;
        _sante = sante;
        _suivi = suivi;
        _suggestions = suggestions;
        _aVenir = aVenir;
        _notes = notes;
        _bibliotheque = bibliotheque;
        _sousTitres = sousTitres;
        _avis = avis;
        _utilisateurs = utilisateurs;
    }

    private bool EstAdmin => User.IsInRole("Administrator");

    private Guid? Moi
    {
        get
        {
            var v = User.Claims.FirstOrDefault(c => c.Type.Equals("Jellyfin-UserId", StringComparison.OrdinalIgnoreCase))?.Value;
            return Guid.TryParse(v, out var g) ? g : null;
        }
    }

    /// <summary>Présence et état de l'extension (le thème s'en sert pour savoir si elle est installée).</summary>
    [HttpGet("Etat")]
    public ActionResult Etat()
    {
        var d = _notes.Donnees;
        return Ok(new
        {
            version = Plugin.Instance?.Version.ToString() ?? string.Empty,
            notes = new { maj = d.Maj, titres = d.Titres.Count, series = d.Episodes.Count, enCours = _notes.EnCours, etape = _notes.Etape },
            sousTitres = new { analyses = _sousTitres.NbAnalyses, enCours = _sousTitres.EnCours, faits = _sousTitres.Faits, aFaire = _sousTitres.AFaire },
            youtube = !string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.YoutubeCle),
            gardien = new { actif = Plugin.Instance?.Configuration.GardienCollections != false, dernierPassage = _gardien.Donnees.DernierPassage, reparations = _gardien.Donnees.Journal.Count, enCours = _gardien.EnCours },
            aVenir = new { maj = _aVenir.Donnees.Maj, aVenir = _aVenir.Donnees.AVenir.Count, manquants = _aVenir.Donnees.Manquants.Count, enCours = _aVenir.EnCours, etape = _aVenir.Etape, tmdb = !string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.TmdbCle) }
        });
    }

    /// <summary>Notes IMDb d'un film ou d'une série (avec ses épisodes), et ses deux classements.</summary>
    [HttpGet("Notes/{id}")]
    public ActionResult Notes([FromRoute] Guid id)
    {
        var item = _bibliotheque.GetItemById(id);
        if (item is Episode ep && ep.Series != null)
        {
            item = ep.Series;
        }
        else if (item is Season sa && sa.Series != null)
        {
            item = sa.Series;
        }

        if (item == null)
        {
            return NotFound();
        }

        var imdb = item.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Imdb);
        var d = _notes.Donnees;
        if (string.IsNullOrEmpty(imdb) || !d.Titres.TryGetValue(imdb, out var n))
        {
            return Ok(new { trouve = false, maj = d.Maj });
        }

        // Classement WolfFlix : parmi les titres du même type de la médiathèque
        var memeType = d.Titres.Values.Where(t => t.Type == n.Type && t.Votes > 0).ToList();
        int rangWf = 1 + memeType.Count(t => t.Note > n.Note || (t.Note == n.Note && t.Votes > n.Votes));

        object? episodes = null;
        if (n.Type == "s" && d.Episodes.TryGetValue(imdb, out var eps))
        {
            // Épisodes présents chez toi : leur identifiant Jellyfin pour ouvrir la fiche
            var chezToi = new Dictionary<(int, int), BaseItem>();
            foreach (var e in _bibliotheque.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = new[] { item.Id },
                Recursive = true
            }))
            {
                if (e.ParentIndexNumber.HasValue && e.IndexNumber.HasValue)
                {
                    chezToi[(e.ParentIndexNumber.Value, e.IndexNumber.Value)] = e;
                }
            }

            episodes = eps.Select(e =>
            {
                chezToi.TryGetValue((e.S, e.E), out var local);
                return new { s = e.S, e = e.E, note = e.N, votes = e.V, id = local?.Id.ToString("N"), nom = local?.Name };
            }).ToList();
        }

        return Ok(new
        {
            trouve = true,
            maj = d.Maj,
            type = n.Type == "s" ? "serie" : "film",
            imdb,
            note = n.Note,
            votes = n.Votes,
            rangGlobal = n.Rang,
            totalGlobal = n.Total,
            votesMin = n.Type == "s" ? Plugin.Instance?.Configuration.VotesMinSeries : Plugin.Instance?.Configuration.VotesMinFilms,
            rangWolfFlix = rangWf,
            totalWolfFlix = memeType.Count,
            episodes
        });
    }

    /// <summary>Lance la mise à jour des notes tout de suite (administrateur).</summary>
    [HttpPost("Notes/MettreAJour")]
    public ActionResult MettreAJour()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        if (!_notes.EnCours)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _notes.MettreAJour(null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // déjà écrit dans le journal de Jellyfin
                }
            });
        }

        return Accepted(new { enCours = true });
    }

    /* ---------- Sous-titres : forcé ou complet ---------- */

    /// <summary>Classement des pistes de sous-titres françaises d'une vidéo. Lance l'analyse si elle n'a jamais été faite.</summary>
    [HttpGet("Pistes/{id}")]
    public ActionResult Pistes([FromRoute] Guid id)
    {
        var item = _bibliotheque.GetItemById(id);
        if (item == null)
        {
            return NotFound();
        }

        var r = _sousTitres.Resultats(item);
        if (r.Count == 0)
        {
            _sousTitres.Demander(item);
        }

        return Ok(r.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => new { classe = kv.Value.Classe, repliques = kv.Value.Repliques }));
    }

    /// <summary>Lance l'analyse de toute la médiathèque (administrateur), 6 h au plus.</summary>
    [HttpPost("Pistes/ToutAnalyser")]
    public ActionResult ToutAnalyser()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        if (!_sousTitres.EnCours)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _sousTitres.ToutAnalyser(null, TimeSpan.FromHours(6), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // déjà écrit dans le journal
                }
            });
        }

        return Accepted();
    }

    /* ---------- Langue des pistes audio (page Santé) ---------- */

    /// <summary>Pistes audio sans langue dans les films sans VF sûre : la page Santé les écoute.</summary>
    [HttpGet("Pistes/AEcouter")]
    public ActionResult PistesAEcouter([FromQuery] bool refaire = false)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        return Ok(_audio.AEcouter(refaire));
    }

    /// <summary>30 secondes d'une piste audio en WAV 16 kHz mono (pour reconnaître la langue).</summary>
    [HttpGet("Pistes/Echantillon/{id}")]
    public async Task<ActionResult> Echantillon([FromRoute] Guid id, [FromQuery] int index, [FromQuery] double debut, CancellationToken annulation)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var item = _bibliotheque.GetItemById(id);
        if (item == null)
        {
            return NotFound();
        }

        var wav = await _audio.Echantillon(item, index, debut, annulation).ConfigureAwait(false);
        return wav == null ? NoContent() : File(wav, "audio/wav");
    }

    /// <summary>Retient la langue d'une piste audio : reconnue à l'écoute (source=ecoute) ou choisie (source=manuel). Langue vide : oublier.</summary>
    [HttpPost("Pistes/Langue/{id}")]
    public ActionResult LanguePiste([FromRoute] Guid id, [FromQuery] int index, [FromQuery] string? langue, [FromQuery] string source = "manuel", [FromQuery] double confiance = 1)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var item = _bibliotheque.GetItemById(id);
        if (item == null)
        {
            return NotFound();
        }

        _audio.Retenir(item, index, langue ?? string.Empty, source == "ecoute" ? "ecoute" : "manuel", confiance);
        return NoContent();
    }

    /* ---------- Modifier un fichier sans réencoder ---------- */

    /// <summary>Retire des pistes de sous-titres (numéros séparés par des virgules) et/ou écrit la langue des pistes audio reconnues.</summary>
    [HttpPost("Fichier/Modifier/{id}")]
    public ActionResult ModifierFichier([FromRoute] Guid id, [FromQuery] string? retirer, [FromQuery] bool langues = false)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var item = _bibliotheque.GetItemById(id);
        if (item == null)
        {
            return NotFound();
        }

        var liste = (retirer ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : -1)
            .Where(i => i >= 0).ToList();
        if (liste.Count == 0 && !langues)
        {
            return BadRequest();
        }

        return _modif.Lancer(item, liste, langues) ? Accepted() : Conflict(new { message = "Une autre modification est en cours." });
    }

    [HttpGet("Fichier/Etat")]
    public ActionResult LireEtatModification()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        return Ok(_modif.Etat);
    }

    /* ---------- Avis du WolfFlix ---------- */

    /// <summary>Corps d'un avis envoyé par le thème.</summary>
    public sealed class AvisRecu
    {
        public double[] Criteres { get; set; } = Array.Empty<double>();

        public string? Commentaire { get; set; }
    }

    /// <summary>Tous les avis d'un film ou d'une série, avec les moyennes et le classement WolfFlix.</summary>
    [HttpGet("Avis/{id}")]
    public ActionResult LireAvis([FromRoute] Guid id)
    {
        var avis = _avis.De(id);
        var moi = Moi?.ToString("N");
        var liste = avis.Select(kv =>
        {
            Guid.TryParse(kv.Key, out var uid);
            var u = uid == Guid.Empty ? null : _utilisateurs.GetUserById(uid);
            return new
            {
                utilisateur = u?.Username ?? "Ancien utilisateur",
                utilisateurId = kv.Key,
                moi = kv.Key == moi,
                note = Math.Round(kv.Value.Note, 2),
                criteres = kv.Value.Criteres,
                commentaire = kv.Value.Commentaire,
                date = kv.Value.Date
            };
        }).OrderByDescending(a => a.moi).ThenByDescending(a => a.date).ToList();

        double? moyenne = liste.Count > 0 ? Math.Round(avis.Values.Average(a => a.Note), 2) : null;
        var parCritere = Enumerable.Range(0, Avis.NbCriteres)
            .Select(i => liste.Count > 0 ? Math.Round(avis.Values.Average(a => a.Criteres.Length > i ? a.Criteres[i] : 0), 2) : (double?)null).ToArray();

        // Classement parmi les titres notés du même type (films avec films, séries avec séries)
        int? rang = null, total = null;
        var item = _bibliotheque.GetItemById(id);
        if (moyenne.HasValue && item != null)
        {
            var type = item.GetBaseItemKind();
            var memes = _avis.Moyennes().Where(kv => Guid.TryParse(kv.Key, out var g) && _bibliotheque.GetItemById(g)?.GetBaseItemKind() == type).ToList();
            total = memes.Count;
            rang = 1 + memes.Count(kv => kv.Value.Moyenne > moyenne.Value || (kv.Value.Moyenne == moyenne.Value && kv.Value.Nb > liste.Count));
        }

        return Ok(new { moyenne, nb = liste.Count, criteres = parCritere, rang, total, admin = EstAdmin, avis = liste });
    }

    /// <summary>Ajoute ou remplace ton avis.</summary>
    [HttpPost("Avis/{id}")]
    public ActionResult EcrireAvis([FromRoute] Guid id, [FromBody] AvisRecu corps)
    {
        var moi = Moi;
        if (moi == null)
        {
            return Unauthorized();
        }

        var item = _bibliotheque.GetItemById(id);
        if (item == null || (item.GetBaseItemKind() != BaseItemKind.Movie && item.GetBaseItemKind() != BaseItemKind.Series))
        {
            return BadRequest("Les avis sont réservés aux films et aux séries.");
        }

        if (corps.Criteres == null || corps.Criteres.Length != Avis.NbCriteres || corps.Criteres.Any(c => c < 0 || c > 5 || double.IsNaN(c)))
        {
            return BadRequest("Il faut 5 notes de 0 à 5.");
        }

        _avis.Enregistrer(id, moi.Value, corps.Criteres, corps.Commentaire);
        return NoContent();
    }

    /// <summary>Retire ton avis (ou, pour un administrateur, celui de n'importe qui).</summary>
    [HttpDelete("Avis/{id}")]
    public ActionResult SupprimerAvis([FromRoute] Guid id, [FromQuery] string? utilisateur)
    {
        var moi = Moi;
        if (moi == null)
        {
            return Unauthorized();
        }

        var cible = moi.Value;
        if (!string.IsNullOrEmpty(utilisateur) && Guid.TryParse(utilisateur, out var autre) && autre != moi.Value)
        {
            if (!EstAdmin)
            {
                return Forbid();
            }

            cible = autre;
        }

        return _avis.Supprimer(id, cible) ? NoContent() : NotFound();
    }

    /* ---------- À venir / Ce qui manque ---------- */

    /// <summary>Prochaines sorties et titres manquants (les éléments ignorés sont retirés, sauf pour l'administrateur qui les voit marqués).</summary>
    [HttpGet("AVenir")]
    public ActionResult LireAVenir()
    {
        var d = _aVenir.Donnees;
        var ignores = _aVenir.Ignores();
        bool admin = EstAdmin;
        object Liste(List<Entree> l) => l.Where(e => admin || !ignores.Contains(e.Cle))
            .Select(e => new { e.Cle, e.Type, e.Titre, e.Detail, e.Date, e.DateFrance, e.Affiche, e.Tmdb, e.Groupe, e.Lien, ignore = ignores.Contains(e.Cle) }).ToList();
        return Ok(new { maj = d.Maj, enCours = _aVenir.EnCours, etape = _aVenir.Etape, admin, aVenir = Liste(d.AVenir), manquants = Liste(d.Manquants) });
    }

    /// <summary>Ignorer (ou ne plus ignorer) une entrée (administrateur).</summary>
    [HttpPost("AVenir/Ignorer")]
    public ActionResult Ignorer([FromQuery] string cle, [FromQuery] bool oui = true)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(cle))
        {
            return BadRequest();
        }

        _aVenir.Ignorer(cle, oui);
        return NoContent();
    }

    /// <summary>Recalcule « À venir » maintenant (administrateur).</summary>
    [HttpPost("AVenir/MettreAJour")]
    public ActionResult MettreAJourAVenir()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        if (!_aVenir.EnCours)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _aVenir.MettreAJour(null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // déjà écrit dans le journal
                }
            });
        }

        return Accepted();
    }
    /// <summary>Suivi personnel : historique complet et objectifs de l'utilisateur connecté.</summary>
    [HttpGet("Suivi")]
    public ActionResult LireSuivi()
    {
        if (Moi is not Guid moi)
        {
            return Unauthorized();
        }

        var l = _suivi.Historique(moi);
        return Ok(new
        {
            lectures = l.Select(x => new { i = x.I, d = x.D, t = x.T, n = x.N, s = x.S, p = x.P, x = x.X, m = x.M, o = x.O }),
            objectifs = _suivi.LireObjectifs(moi)
        });
    }

    /// <summary>Objectifs de l'année.</summary>
    [HttpPost("Suivi/Objectifs")]
    public ActionResult EcrireObjectifs([FromBody] Objectifs objectifs)
    {
        if (Moi is not Guid moi)
        {
            return Unauthorized();
        }

        _suivi.EcrireObjectifs(moi, objectifs);
        return Ok(_suivi.LireObjectifs(moi));
    }

    /// <summary>Retire une entrée de son historique.</summary>
    [HttpDelete("Suivi/Lecture")]
    public ActionResult RetirerLecture([FromQuery] string item, [FromQuery] DateTime date)
    {
        if (Moi is not Guid moi)
        {
            return Unauthorized();
        }

        return _suivi.Retirer(moi, item ?? string.Empty, date) ? NoContent() : NotFound();
    }
    /// <summary>Sagas (type=s) ou cycles (type=c) possibles, d'après TMDB et Wikidata. Administrateurs seulement.</summary>
    [HttpGet("Suggestions")]
    public ActionResult LireSuggestions([FromQuery] string type = "s")
    {
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        var d = _suggestions.Donnees;
        if (d == null && !_suggestions.EnCours)
        {
            _suggestions.Demarrer();
        }

        var ignorees = new HashSet<string>(Services.AVenir.Lire<List<string>>("suggestions-ignorees.json") ?? new List<string>());
        var liste = (type == "c" ? d?.Cycles : d?.Sagas) ?? new List<Proposition>();
        return Ok(new
        {
            enCours = _suggestions.EnCours,
            etape = _suggestions.Etape,
            maj = d?.Maj,
            tmdb = !string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.TmdbCle),
            propositions = liste.Where(p => !ignorees.Contains(p.Cle))
        });
    }

    /// <summary>Relance la recherche de sagas et cycles possibles.</summary>
    [HttpPost("Suggestions/Calculer")]
    public ActionResult CalculerSuggestions()
    {
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        _suggestions.Demarrer();
        return Accepted();
    }

    /// <summary>Ne plus proposer une saga ou un cycle.</summary>
    [HttpPost("Suggestions/Ignorer")]
    public ActionResult IgnorerSuggestion([FromQuery] string cle)
    {
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        var l = Services.AVenir.Lire<List<string>>("suggestions-ignorees.json") ?? new List<string>();
        if (!string.IsNullOrEmpty(cle) && !l.Contains(cle))
        {
            l.Add(cle);
            Services.AVenir.Ecrire("suggestions-ignorees.json", l);
        }

        return NoContent();
    }

    /// <summary>Santé du serveur (administrateurs).</summary>
    [HttpGet("Sante")]
    public ActionResult LireSante()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var d = _sante.Donnees;
        if ((d == null || DateTime.UtcNow - d.Maj > TimeSpan.FromHours(6)) && !_sante.EnCours)
        {
            _sante.Demarrer();
        }

        return Ok(new { enCours = _sante.EnCours, donnees = d });
    }

    [HttpPost("Sante/Calculer")]
    public ActionResult CalculerSante()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        _sante.Demarrer();
        return Accepted();
    }

    [HttpPost("Sante/AlertesLues")]
    public ActionResult AlertesLues()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        _sante.EffacerAlertes();
        return NoContent();
    }

    /// <summary>Journal d'activité : dernières lectures (qui, quoi, direct ou transcodé et pourquoi).</summary>
    [HttpGet("Journal")]
    public ActionResult LireJournal([FromQuery] int jours = 30)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var depuis = DateTime.UtcNow.AddDays(-Math.Clamp(jours, 1, 3650));
        return Ok(_journal.Lire().Where(l => l.Fin >= depuis).ToList());
    }

    /// <summary>Gardien des sagas et cycles : dernières réparations (administrateurs).</summary>
    [HttpGet("Gardien")]
    public ActionResult LireGardien()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var d = _gardien.Donnees;
        var attente = d.Collections.SelectMany(c => c.Value.Membres
                .Where(m => d.DernierPassage - m.Value.Vu > TimeSpan.FromMinutes(5))
                .Select(m => new { collection = c.Value.Nom, collectionId = c.Key, titre = (m.Value.SerieNom.Length > 0 ? m.Value.SerieNom + " — " : string.Empty) + m.Value.Nom, depuis = m.Value.Vu }))
            .OrderByDescending(x => x.depuis).Take(100).ToList();
        return Ok(new
        {
            actif = Plugin.Instance?.Configuration.GardienCollections != false,
            enCours = _gardien.EnCours,
            dernierPassage = d.DernierPassage,
            collections = d.Collections.Count,
            journal = d.Journal.Take(100),
            enAttente = attente
        });
    }

    [HttpPost("Gardien/Verifier")]
    public ActionResult VerifierGardien()
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        _ = Task.Run(() => _gardien.Verifier(CancellationToken.None));
        return Accepted();
    }

    private async Task<string?> LireWeb(string url, string cle, TimeSpan duree)
    {
        if (CacheWeb.TryGetValue(cle, out var c) && DateTime.UtcNow - c.Quand < duree)
        {
            return c.Corps;
        }

        // Fiches TMDB : gardées aussi sur le disque (et préparées à l'avance par la tâche « Préparer les fiches »)
        var disque = cle.StartsWith("tmdb|", StringComparison.Ordinal) && duree >= TimeSpan.FromDays(1);
        if (disque && _fiches.LireMemo("web|" + cle, duree) is { } garde)
        {
            if (garde.Length < 1_000_000 && CacheWeb.Count <= 400)
            {
                CacheWeb[cle] = (DateTime.UtcNow, garde);
            }

            return garde;
        }

        using var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        using var r = await client.GetAsync(url).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode)
        {
            return null;
        }

        var corps = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
        // Mémoire : 400 réponses au plus, et pas les très grosses (elles restent sur le disque)
        if (CacheWeb.Count > 400)
        {
            CacheWeb.Clear();
        }

        if (corps.Length < 1_000_000)
        {
            CacheWeb[cle] = (DateTime.UtcNow, corps);
        }
        if (disque)
        {
            _fiches.EcrireMemo("web|" + cle, corps, 4_000_000);
        }

        return corps;
    }

    /// <summary>Relais TMDB pour les bandes-annonces : la clé reste sur le serveur (réglages de l'extension).</summary>
    [HttpGet("Tmdb")]
    public async Task<ActionResult> Tmdb(
        [FromQuery] string chemin,
        [FromQuery] string? language,
        [FromQuery(Name = "include_video_language")] string? langues,
        [FromQuery(Name = "external_source")] string? source,
        [FromQuery(Name = "append_to_response")] string? ajouts,
        [FromQuery(Name = "include_image_language")] string? languesImages,
        [FromQuery] string? query,
        [FromQuery] int? year)
    {
        var cle = Plugin.Instance?.Configuration.TmdbCle;
        if (string.IsNullOrWhiteSpace(cle))
        {
            return NotFound(new { erreur = "pas de clé TMDB dans les réglages de l'extension" });
        }

        chemin = (chemin ?? string.Empty).Trim('/');
        if (!CheminTmdb.IsMatch(chemin) || (source != null && source is not ("imdb_id" or "tvdb_id"))
            || (ajouts != null && !ParamTmdb.IsMatch(ajouts)) || (languesImages != null && !ParamTmdb.IsMatch(languesImages))
            || (language != null && !ParamTmdb.IsMatch(language.ToLowerInvariant())))
        {
            return BadRequest();
        }

        var q = "api_key=" + Uri.EscapeDataString(cle.Trim());
        if (!string.IsNullOrEmpty(language))
        {
            q += "&language=" + Uri.EscapeDataString(language);
        }

        if (!string.IsNullOrEmpty(langues))
        {
            q += "&include_video_language=" + Uri.EscapeDataString(langues);
        }

        if (!string.IsNullOrEmpty(source))
        {
            q += "&external_source=" + source;
        }

        if (!string.IsNullOrEmpty(query))
        {
            if (query.Length > 120)
            {
                return BadRequest();
            }

            q += "&query=" + Uri.EscapeDataString(query);
        }

        if (year is > 1800 and < 2200)
        {
            q += "&year=" + year.Value;
        }

        if (!string.IsNullOrEmpty(ajouts))
        {
            q += "&append_to_response=" + ajouts;
        }

        if (!string.IsNullOrEmpty(languesImages))
        {
            q += "&include_image_language=" + languesImages;
        }

        // Fiches (distribution, images, personnes) : gardées 7 jours (aussi sur le disque) ; recherches 3 jours ; vidéos 12 h
        var duree = chemin.EndsWith("videos", StringComparison.Ordinal) ? TimeSpan.FromHours(12) : chemin.StartsWith("search/", StringComparison.Ordinal) ? TimeSpan.FromDays(3) : TimeSpan.FromDays(7);
        var corps = await LireWeb("https://api.themoviedb.org/3/" + chemin + "?" + q, Preparation.CleTmdb(chemin, language, langues, source, ajouts, languesImages, query, year), duree).ConfigureAwait(false);
        return corps == null ? StatusCode(502) : Content(corps, "application/json");
    }

    /// <summary>Recherche YouTube (si une clé YouTube est enregistrée dans les réglages de l'extension).</summary>
    [HttpGet("Youtube")]
    public async Task<ActionResult> Youtube([FromQuery] string q)
    {
        var cle = Plugin.Instance?.Configuration.YoutubeCle;
        if (string.IsNullOrWhiteSpace(cle))
        {
            return NotFound(new { erreur = "pas de clé YouTube dans les réglages de l'extension" });
        }

        if (string.IsNullOrWhiteSpace(q) || q.Length > 200)
        {
            return BadRequest();
        }

        var url = "https://www.googleapis.com/youtube/v3/search?part=snippet&type=video&videoEmbeddable=true&maxResults=15&relevanceLanguage=fr&regionCode=FR&q="
                  + Uri.EscapeDataString(q) + "&key=" + Uri.EscapeDataString(cle.Trim());
        var corps = await LireWeb(url, "yt|" + q.ToLowerInvariant(), TimeSpan.FromDays(7)).ConfigureAwait(false);
        return corps == null ? StatusCode(502) : Content(corps, "application/json");
    }

    /// <summary>OMDb (clé facultative dans les réglages) : notes, récompenses, box-office. Gardé 7 jours.</summary>
    [HttpGet("Omdb")]
    public async Task<ActionResult> Omdb([FromQuery] string imdb)
    {
        var cle = Plugin.Instance?.Configuration.OmdbCle;
        if (string.IsNullOrWhiteSpace(cle))
        {
            return NotFound(new { erreur = "pas de clé OMDb dans les réglages de l'extension" });
        }

        if (string.IsNullOrEmpty(imdb) || !System.Text.RegularExpressions.Regex.IsMatch(imdb, @"^tt\d{5,10}$"))
        {
            return BadRequest();
        }

        var corps = await LireWeb("https://www.omdbapi.com/?i=" + imdb + "&tomatoes=true&apikey=" + Uri.EscapeDataString(cle.Trim()), "omdb|" + imdb, TimeSpan.FromDays(7)).ConfigureAwait(false);
        return corps == null ? StatusCode(502) : Content(corps, "application/json");
    }

    /// <summary>Voix française (France) d'un acteur dans un film ou une série, d'après le Wiki Doublage francophone.</summary>
    [HttpGet("Voix")]
    public async Task<ActionResult> Voix([FromQuery] string acteur, [FromQuery] string titres, [FromQuery] int? annee, CancellationToken annulation)
    {
        if (string.IsNullOrWhiteSpace(acteur) || acteur.Length > 100 || string.IsNullOrWhiteSpace(titres) || titres.Length > 400)
        {
            return BadRequest();
        }

        var c = await _wikiDoublage.Trouver(acteur.Trim(), titres.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), annee, annulation).ConfigureAwait(false);
        return Ok(new { comedien = c, source = "Wiki Doublage francophone" });
    }

    /// <summary>Corps de « VoixLot ».</summary>
    public sealed class DemandeVoix
    {
        public List<string> Acteurs { get; set; } = new();

        public List<string> Titres { get; set; } = new();

        public int? Annee { get; set; }
    }

    /// <summary>Voix françaises de plusieurs acteurs d'un même film, en parallèle (25 s au plus).</summary>
    [HttpPost("VoixLot")]
    public async Task<ActionResult> VoixLot([FromBody] DemandeVoix demande, CancellationToken annulation)
    {
        if (demande?.Acteurs == null || demande.Acteurs.Count == 0 || demande.Acteurs.Count > 20 || demande.Titres == null || demande.Titres.Count == 0 || demande.Titres.Count > 4)
        {
            return BadRequest();
        }

        using var limite = CancellationTokenSource.CreateLinkedTokenSource(annulation);
        limite.CancelAfter(TimeSpan.FromSeconds(25));
        var res = new ConcurrentDictionary<string, string>();
        try
        {
            await Parallel.ForEachAsync(demande.Acteurs.Where(a => !string.IsNullOrWhiteSpace(a) && a.Length <= 100).Distinct(), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = limite.Token }, async (a, jeton) =>
            {
                var c = await _wikiDoublage.Trouver(a.Trim(), demande.Titres.Where(t => !string.IsNullOrWhiteSpace(t) && t.Length <= 150).ToList(), demande.Annee, jeton).ConfigureAwait(false);
                if (c != null)
                {
                    res[a] = c;
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!annulation.IsCancellationRequested)
        {
            // temps écoulé : on rend ce qui est trouvé (le reste sera prêt la prochaine fois)
        }

        return Ok(new { voix = res });
    }

    /// <summary>Mémo du thème (fiche déjà rassemblée), gardé 30 jours sur le serveur.</summary>
    [HttpGet("Memo")]
    public ActionResult LireMemo([FromQuery] string cle)
    {
        if (string.IsNullOrEmpty(cle) || cle.Length > 200)
        {
            return BadRequest();
        }

        var j = _fiches.LireMemo("theme|" + cle, TimeSpan.FromDays(30));
        return j == null ? NotFound() : Content(j, "application/json");
    }

    /// <summary>Enregistre un mémo du thème (JSON, 600 Ko au plus).</summary>
    [HttpPost("Memo")]
    [Consumes("application/json")]
    public async Task<ActionResult> EcrireMemo([FromQuery] string cle)
    {
        if (string.IsNullOrEmpty(cle) || cle.Length > 200)
        {
            return BadRequest();
        }

        using var lecteur = new StreamReader(Request.Body);
        var corps = await lecteur.ReadToEndAsync().ConfigureAwait(false);
        return _fiches.EcrireMemo("theme|" + cle, corps) ? Ok() : BadRequest();
    }

    /// <summary>Plusieurs mémos du thème en UNE demande (clés séparées par « | », 20 au plus) : { clé : mémo }.
    /// Les clés absentes ou trop anciennes ne sont pas dans la réponse.</summary>
    [HttpGet("Memos")]
    public ActionResult LireMemos([FromQuery] string cles)
    {
        if (string.IsNullOrEmpty(cles) || cles.Length > 6000)
        {
            return BadRequest();
        }

        var sortie = new System.Text.StringBuilder("{");
        var premier = true;
        foreach (var cle in cles.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(20))
        {
            if (cle.Length > 200)
            {
                continue;
            }

            var j = _fiches.LireMemo("theme|" + cle, TimeSpan.FromDays(30));
            if (j == null)
            {
                continue;
            }

            if (!premier)
            {
                sortie.Append(',');
            }

            premier = false;
            sortie.Append(System.Text.Json.JsonSerializer.Serialize(cle)).Append(':').Append(j);
        }

        sortie.Append('}');
        return Content(sortie.ToString(), "application/json");
    }

    /// <summary>Enregistre plusieurs mémos du thème d'un coup : { clé : mémo } (20 au plus, 600 Ko chacun).</summary>
    [HttpPost("Memos")]
    [Consumes("application/json")]
    public async Task<ActionResult> EcrireMemos()
    {
        using var lecteur = new StreamReader(Request.Body);
        var corps = await lecteur.ReadToEndAsync().ConfigureAwait(false);
        if (corps.Length > 6_000_000)
        {
            return BadRequest();
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(corps);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return BadRequest();
            }

            var n = 0;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (++n > 20)
                {
                    break;
                }

                if (string.IsNullOrEmpty(p.Name) || p.Name.Length > 200)
                {
                    continue;
                }

                _fiches.EcrireMemo("theme|" + p.Name, p.Value.GetRawText());
            }

            return Ok();
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest();
        }
    }

    /// <summary>Corps de « Possede ».</summary>
    public sealed class DemandePossede
    {
        public List<TitreCherche> Titres { get; set; } = new();
    }

    /// <summary>Titres d'une filmographie présents sur le serveur (identifiants TMDB / IMDb, sinon titre + année).</summary>
    [HttpPost("Possede")]
    public ActionResult Possede([FromBody] DemandePossede demande)
    {
        if (demande?.Titres == null || demande.Titres.Count > 1500)
        {
            return BadRequest();
        }

        return Ok(new { titres = _fiches.Possede(demande.Titres, Moi) });
    }

    /// <summary>Statistiques des séries : moyenne des notes des épisodes et séries sans fichier (calcul serveur, 30 min).</summary>
    [HttpGet("Series/Stats")]
    public ActionResult StatsSeries() => Ok(_fiches.StatsSeries());

    /// <summary>Personne Jellyfin par identifiant TMDB (ou par nom).</summary>
    [HttpGet("Personne")]
    public ActionResult Personne([FromQuery] string? tmdb, [FromQuery] string? nom)
    {
        if ((tmdb != null && !System.Text.RegularExpressions.Regex.IsMatch(tmdb, @"^\d{1,10}$")) || (nom != null && nom.Length > 120))
        {
            return BadRequest();
        }

        var p = _fiches.Personne(tmdb, nom);
        return p == null ? NotFound() : Ok(new { id = p.Id.ToString("N"), nom = p.Name });
    }

    /// <summary>Corps de « Traduire » : textes à mettre en français.</summary>
    public sealed class DemandeTraduction
    {
        public List<string> Textes { get; set; } = new();
    }

    /// <summary>Traduit en français (anecdotes, biographies, mots-clés trouvés en anglais). 60 textes au plus.</summary>
    [HttpPost("Traduire")]
    public async Task<ActionResult> Traduire([FromBody] DemandeTraduction demande, CancellationToken annulation)
    {
        if (demande?.Textes == null || demande.Textes.Count > 60 || demande.Textes.Sum(t => (t ?? string.Empty).Length) > 60000)
        {
            return BadRequest();
        }

        var r = await _traduction.Traduire(demande.Textes, annulation).ConfigureAwait(false);
        return Ok(new { textes = r });
    }

    /// <summary>
    /// Sources supplémentaires d'une fiche (IMDb, articles, Cinecdote, AlloDoublage, Planète Jeunesse) : déjà
    /// préparées par la tâche, sinon rassemblées maintenant (jusqu'à 4 minutes, gardées ensuite).
    /// </summary>
    [HttpGet("Extras/{id}")]
    public async Task<ActionResult> Extras([FromRoute] Guid id, [FromQuery] int? attente, CancellationToken annulation)
    {
        // Le thème 2.40+ demande « attente=4 » : réponse 202 rapide, la recherche continue seule et il redemande plus tard.
        // Une connexion n'est plus bloquée une minute et demie (sur téléphone, ça gelait tout le reste).
        var secondes = Math.Clamp(attente ?? 90, 0, 90);
        var t = _preparation.ExtrasPourFiche(id);
        var fini = await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(secondes), annulation)).ConfigureAwait(false);
        if (fini != t)
        {
            return StatusCode(202);
        }

        var d = await t.ConfigureAwait(false);
        return d == null ? NotFound() : Content(d.ToJsonString(), "application/json");
    }

    /// <summary>Secrets de tournage AlloCiné (identifiant AlloCiné donné par Wikidata).</summary>
    [HttpGet("Allocine")]
    public async Task<ActionResult> SecretsAllocine([FromQuery] long id, [FromQuery] bool serie, CancellationToken annulation)
    {
        if (id <= 0)
        {
            return BadRequest();
        }

        var l = await _allocine.Secrets(id, serie, annulation).ConfigureAwait(false);
        return Ok(new { anecdotes = l.Select(a => new { titre = a.Titre, texte = a.Texte }) });
    }

    /// <summary>Intros et génériques : état de l'analyse.</summary>
    [HttpGet("Generiques")]
    public ActionResult EtatGeneriques()
    {
        var c = _generiques.Compter();
        return Ok(new { enCours = _generiques.EnCours, etape = _generiques.Etape, titres = c.Titres, intros = c.Intros, generiques = c.Generiques, verifies = c.Verifies });
    }

    /// <summary>Intros, rappels, aperçus et génériques retenus pour un épisode ou un film (secondes, sources).</summary>
    [HttpGet("Generiques/{id}")]
    public ActionResult GeneriquesEpisode([FromRoute] Guid id)
    {
        var item = _bibliotheque.GetItemById(id);
        if (item == null)
        {
            return NotFound();
        }

        return Ok(new { moments = _generiques.Retenus(item).Select(m => new { type = m.Type, debut = m.Debut, fin = m.Fin, sources = m.Sources, verifie = m.Verifie }) });
    }

    /// <summary>Correction de l'administrateur pour un épisode (valeurs absentes = pas d'intro / pas de générique).</summary>
    [HttpPost("Generiques/{id}")]
    public ActionResult CorrigerGeneriques([FromRoute] Guid id, [FromQuery] double? introDebut, [FromQuery] double? introFin, [FromQuery] double? generiqueDebut, [FromQuery] double? generiqueFin)
    {
        if (!EstAdmin)
        {
            return Forbid();
        }

        var item = _bibliotheque.GetItemById(id);
        if (item == null)
        {
            return NotFound();
        }

        _generiques.Corriger(item, introDebut, introFin, generiqueDebut, generiqueFin);
        return Ok();
    }
}
