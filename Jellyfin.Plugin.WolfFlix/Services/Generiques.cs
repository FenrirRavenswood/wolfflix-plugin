using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Un moment (intro, générique…) proposé par une source.</summary>
public sealed class Candidat
{
    /// <summary>intro, generique, rappel, apercu.</summary>
    public string Type { get; set; } = string.Empty;

    public double Debut { get; set; }

    public double Fin { get; set; }

    /// <summary>manuel, chapitres, theintrodb, skipdb, empreinte, images.</summary>
    public string Source { get; set; } = string.Empty;
}

/// <summary>Ce que WolfFlix sait d'un épisode ou d'un film.</summary>
public sealed class FicheSegments
{
    public long Taille { get; set; }

    public DateTime Modifie { get; set; }

    public List<Candidat> Candidats { get; set; } = new();

    /// <summary>Empreinte audio faite (séries).</summary>
    public bool Empreinte { get; set; }

    /// <summary>Analyse des images de fin faite (générique sur fond noir).</summary>
    public bool Images { get; set; }

    /// <summary>Dernière demande aux bases communautaires (TheIntroDB, SkipDB).</summary>
    public DateTime Bases { get; set; }

    /// <summary>Corrigé à la main : seuls les moments « manuel » comptent.</summary>
    public bool Manuel { get; set; }
}

/// <summary>Moment retenu après comparaison des sources.</summary>
public sealed class MomentRetenu
{
    public string Type { get; set; } = string.Empty;

    public double Debut { get; set; }

    public double Fin { get; set; }

    /// <summary>Sources d'accord (2 ou plus = vérifié).</summary>
    public List<string> Sources { get; set; } = new();

    public bool Verifie => Sources.Count >= 2 || Sources.Contains("manuel");
}

/// <summary>
/// Intros, rappels, aperçus et génériques de fin, pour les séries ET les films. Plusieurs sources sont
/// croisées : chapitres du fichier, bases communautaires gratuites (TheIntroDB, SkipDB), empreinte audio
/// (la même musique d'un épisode à l'autre, Chromaprint du ffmpeg de Jellyfin) et images de fin (générique
/// sur fond noir). Quand deux sources tombent d'accord (à 5 s près), le moment est « vérifié » ; sinon la
/// source la plus sûre l'emporte. Le résultat est donné à Jellyfin comme « segments ».
/// </summary>
public sealed partial class Generiques
{
    /// <summary>Durée d'un point d'empreinte Chromaprint (secondes).</summary>
    private const double Point = 0.1238;

    private static readonly string[] Priorite = { "manuel", "chapitres", "theintrodb", "skipdb", "empreinte", "images" };

    private readonly ILibraryManager _bibliotheque;
    private readonly IMediaEncoder _encodeur;
    private readonly IChapterManager _chapitres;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<Generiques> _log;
    private readonly ConcurrentDictionary<string, FicheSegments> _donnees = new();
    private readonly object _verrouFichier = new();
    private readonly SemaphoreSlim _verrouWeb = new(1, 1);
    private bool _charge;

    public Generiques(ILibraryManager bibliotheque, IMediaEncoder encodeur, IChapterManager chapitres, IHttpClientFactory http, ILogger<Generiques> log)
    {
        _bibliotheque = bibliotheque;
        _encodeur = encodeur;
        _chapitres = chapitres;
        _http = http;
        _log = log;
    }

    public bool EnCours { get; private set; }

    public string Etape { get; private set; } = string.Empty;

    private static string Chemin
    {
        get
        {
            var d = Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "wolfflix");
            Directory.CreateDirectory(d);
            return Path.Combine(d, "segments.json");
        }
    }

    private void Charger()
    {
        if (_charge)
        {
            return;
        }

        lock (_verrouFichier)
        {
            if (_charge)
            {
                return;
            }

            try
            {
                if (File.Exists(Chemin))
                {
                    var d = JsonSerializer.Deserialize<Dictionary<string, FicheSegments>>(File.ReadAllText(Chemin));
                    if (d != null)
                    {
                        foreach (var kv in d)
                        {
                            _donnees[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "WolfFlix : segments.json illisible");
            }

            _charge = true;
        }
    }

    private void Enregistrer()
    {
        lock (_verrouFichier)
        {
            try
            {
                var tmp = Chemin + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, FicheSegments>(_donnees)));
                File.Move(tmp, Chemin, true);
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "WolfFlix : impossible d'enregistrer segments.json");
            }
        }
    }

    private static string Cle(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private static double Duree(BaseItem item) => (item.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;

    /// <summary>Fiche encore valable (fichier inchangé), ou fiche neuve.</summary>
    private FicheSegments Fiche(BaseItem item, bool creer)
    {
        Charger();
        var k = Cle(item.Id);
        if (_donnees.TryGetValue(k, out var f) && (f.Manuel || (f.Taille == (item.Size ?? 0) && Math.Abs((f.Modifie - item.DateModified).TotalSeconds) < 2)))
        {
            return f;
        }

        var neuve = new FicheSegments { Taille = item.Size ?? 0, Modifie = item.DateModified };
        if (creer)
        {
            _donnees[k] = neuve;
        }

        return neuve;
    }

    public void Oublier(Guid id)
    {
        Charger();
        if (_donnees.TryRemove(Cle(id), out _))
        {
            Enregistrer();
        }
    }

    /// <summary>Correction de l'administrateur (null = pas d'intro / pas de générique).</summary>
    public void Corriger(BaseItem item, double? introDebut, double? introFin, double? genDebut, double? genFin)
    {
        var f = Fiche(item, true);
        f.Manuel = true;
        f.Candidats.RemoveAll(c => c.Source == "manuel");
        if (introDebut.HasValue && introFin.HasValue)
        {
            f.Candidats.Add(new Candidat { Type = "intro", Debut = introDebut.Value, Fin = introFin.Value, Source = "manuel" });
        }

        if (genDebut.HasValue && genFin.HasValue)
        {
            f.Candidats.Add(new Candidat { Type = "generique", Debut = genDebut.Value, Fin = genFin.Value, Source = "manuel" });
        }

        Enregistrer();
    }

    /// <summary>Moments retenus pour un titre (comparaison des sources).</summary>
    public List<MomentRetenu> Retenus(BaseItem item)
    {
        var f = Fiche(item, false);
        var d = Duree(item);
        var res = new List<MomentRetenu>();
        foreach (var type in new[] { "rappel", "intro", "apercu", "generique" })
        {
            var liste = f.Candidats.Where(c => c.Type == type && (!f.Manuel || c.Source == "manuel") && Plausible(c, d)).ToList();
            if (liste.Count == 0)
            {
                continue;
            }

            MomentRetenu? mieux = null;
            var mieuxRang = int.MaxValue;
            foreach (var c in liste)
            {
                var accord = liste.Where(o => Math.Abs(o.Debut - c.Debut) <= 5 && Math.Abs(o.Fin - c.Fin) <= 5).ToList();
                var sources = accord.Select(o => o.Source).Distinct().ToList();
                var rang = Array.IndexOf(Priorite, c.Source);
                if (mieux == null || sources.Count > mieux.Sources.Count || (sources.Count == mieux.Sources.Count && rang < mieuxRang))
                {
                    mieux = new MomentRetenu { Type = type, Debut = accord.Average(o => o.Debut), Fin = accord.Average(o => o.Fin), Sources = sources };
                    mieuxRang = rang;
                }
            }

            if (mieux != null)
            {
                res.Add(mieux);
            }
        }

        return res;
    }

    private static bool Plausible(Candidat c, double duree)
    {
        var lg = c.Fin - c.Debut;
        if (lg < 3 || c.Debut < 0 || (duree > 0 && c.Fin > duree + 5))
        {
            return false;
        }

        return c.Type switch
        {
            "intro" => lg <= 240 && (duree <= 0 || c.Debut < duree * 0.5),
            "rappel" => lg <= 300 && (duree <= 0 || c.Debut < duree * 0.3),
            "generique" => lg >= 8 && lg <= 1200 && (duree <= 0 || c.Debut > duree * 0.5),
            "apercu" => lg <= 300 && (duree <= 0 || c.Debut > duree * 0.5),
            _ => false
        };
    }

    public (int Titres, int Intros, int Generiques, int Verifies) Compter()
    {
        Charger();
        var intros = 0;
        var gens = 0;
        var verif = 0;
        foreach (var kv in _donnees)
        {
            if (!Guid.TryParse(kv.Key, out var id))
            {
                continue;
            }

            var item = _bibliotheque.GetItemById(id);
            if (item == null)
            {
                continue;
            }

            var r = Retenus(item);
            intros += r.Any(x => x.Type == "intro") ? 1 : 0;
            gens += r.Any(x => x.Type == "generique") ? 1 : 0;
            verif += r.Any(x => x.Verifie) ? 1 : 0;
        }

        return (_donnees.Count, intros, gens, verif);
    }

    /// <summary>Segments à donner à Jellyfin (null = rien de connu : on garde ce qu'il a).</summary>
    public IReadOnlyList<MediaSegmentDto>? Segments(BaseItem item)
    {
        Charger();
        if (!_donnees.ContainsKey(Cle(item.Id)))
        {
            return null;
        }

        return Retenus(item).Select(m => new MediaSegmentDto
        {
            ItemId = item.Id,
            Type = m.Type switch { "intro" => MediaSegmentType.Intro, "rappel" => MediaSegmentType.Recap, "apercu" => MediaSegmentType.Preview, _ => MediaSegmentType.Outro },
            StartTicks = (long)(m.Debut * TimeSpan.TicksPerSecond),
            EndTicks = (long)(m.Fin * TimeSpan.TicksPerSecond)
        }).ToList();
    }

    private static void Remplacer(FicheSegments f, string source, IEnumerable<Candidat> nouveaux)
    {
        f.Candidats.RemoveAll(c => c.Source == source);
        f.Candidats.AddRange(nouveaux);
    }

    /* ---------- Analyse complète (tâche planifiée) ---------- */

    /// <summary>Toutes les sources, pour les épisodes et les films ; s'arrête au bout de <paramref name="duree"/>.</summary>
    public async Task<List<BaseItem>> ToutAnalyser(IProgress<double> progres, TimeSpan duree, CancellationToken annulation)
    {
        Charger();
        var faits = new HashSet<BaseItem>();
        if (EnCours)
        {
            return faits.ToList();
        }

        EnCours = true;
        var debut = DateTime.UtcNow;
        bool Temps() => DateTime.UtcNow - debut > duree;
        try
        {
            var titres = _bibliotheque.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie },
                Recursive = true,
                IsVirtualItem = false
            }).Where(e => !string.IsNullOrEmpty(e.Path) && File.Exists(e.Path) && Duree(e) > 300).ToList();

            // 1. Chapitres du fichier (instantané)
            Etape = "chapitres";
            foreach (var t in titres)
            {
                var f = Fiche(t, true);
                var avant = f.Candidats.Count(c => c.Source == "chapitres");
                Remplacer(f, "chapitres", DepuisChapitres(t));
                if (avant != f.Candidats.Count(c => c.Source == "chapitres"))
                {
                    faits.Add(t);
                }
            }

            progres.Report(5);

            // 2. Bases communautaires : 4 000 demandes au plus par nuit ; sans réponse, on redemande au bout de 30 jours
            var demandes = 0;
            var aDemander = titres.Where(t => { var f = Fiche(t, true); return f.Bases == default || DateTime.UtcNow - f.Bases > TimeSpan.FromDays(f.Candidats.Any(c => c.Source is "theintrodb" or "skipdb") ? 120 : 30); }).ToList();
            for (var i = 0; i < aDemander.Count && demandes < 4000 && !Temps(); i++)
            {
                annulation.ThrowIfCancellationRequested();
                var t = aDemander[i];
                Etape = "bases communautaires : " + t.Name;
                var f = Fiche(t, true);
                var tidb = await TheIntroDb(t, annulation).ConfigureAwait(false);
                var skip = await SkipDb(t, annulation).ConfigureAwait(false);
                demandes++;
                if (tidb != null)
                {
                    Remplacer(f, "theintrodb", tidb);
                }

                if (skip != null)
                {
                    Remplacer(f, "skipdb", skip);
                }

                f.Bases = DateTime.UtcNow;
                if (tidb?.Count > 0 || skip?.Count > 0)
                {
                    faits.Add(t);
                }

                if (i % 200 == 0)
                {
                    progres.Report(5 + (35.0 * i / Math.Max(1, aDemander.Count)));
                    Enregistrer();
                }
            }

            Enregistrer();
            progres.Report(40);

            // 3. Empreinte audio des saisons pas encore faites
            var saisons = titres.OfType<Episode>().GroupBy(e => e.SeasonId != Guid.Empty ? e.SeasonId : e.ParentId)
                .Where(g => g.Count() >= 2 && g.Any(e => !Fiche(e, true).Empreinte)).ToList();
            var n = 0;
            foreach (var saison in saisons)
            {
                annulation.ThrowIfCancellationRequested();
                if (Temps())
                {
                    break;
                }

                var liste = saison.OrderBy(e => e.IndexNumber ?? 0).ToList();
                Etape = "empreinte : " + (liste[0].SeriesName ?? string.Empty) + " — saison " + (liste[0].ParentIndexNumber ?? 0);
                try
                {
                    await AnalyserSaison(liste, annulation).ConfigureAwait(false);
                    foreach (var e in liste)
                    {
                        faits.Add(e);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "WolfFlix : empreinte impossible pour {Saison}", Etape);
                }

                n++;
                progres.Report(40 + (40.0 * n / Math.Max(1, saisons.Count)));
                Enregistrer();
            }

            // 4. Images de fin des films (générique sur fond noir), seulement s'ils n'ont pas déjà un générique sûr
            var films = titres.OfType<Movie>().Where(m => { var f = Fiche(m, true); return !f.Images && !f.Candidats.Any(c => c.Type == "generique" && c.Source is "chapitres" or "theintrodb" or "skipdb" or "manuel"); }).ToList();
            n = 0;
            foreach (var m in films)
            {
                annulation.ThrowIfCancellationRequested();
                if (Temps())
                {
                    break;
                }

                Etape = "images de fin : " + m.Name;
                var f = Fiche(m, true);
                var c = await GeneriqueParImages(m, annulation).ConfigureAwait(false);
                Remplacer(f, "images", c == null ? Array.Empty<Candidat>() : new[] { c });
                f.Images = true;
                if (c != null)
                {
                    faits.Add(m);
                }

                n++;
                if (n % 25 == 0)
                {
                    progres.Report(80 + (20.0 * n / Math.Max(1, films.Count)));
                    Enregistrer();
                }
            }

            Enregistrer();
        }
        finally
        {
            EnCours = false;
            Etape = string.Empty;
        }

        return faits.ToList();
    }

    /* ---------- Source : chapitres ---------- */

    [GeneratedRegex(@"^\s*(\d+\s*[-.:]\s*)?(intro(duction)?|opening( credits| titles?| theme)?|ouverture|g[ée]n[ée]rique( de d[ée]but| d'ouverture)?|title sequence|main titles?|op|cold open)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapIntro();

    [GeneratedRegex(@"^\s*(\d+\s*[-.:]\s*)?((end(ing)?|closing) ?(credits|titles)?|credits|g[ée]n[ée]rique( de fin)?|outro|ed|fin|end)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapFin();

    [GeneratedRegex(@"recap|previously|pr[ée]c[ée]demment|r[ée]sum[ée]|dans les [ée]pisodes pr[ée]c[ée]dents", RegexOptions.IgnoreCase)]
    private static partial Regex ChapRappel();

    [GeneratedRegex(@"preview|next (time|episode|week)|prochain(ement| [ée]pisode)|aper[çc]u|[àa] suivre|bande[- ]annonce", RegexOptions.IgnoreCase)]
    private static partial Regex ChapApercu();

    private List<Candidat> DepuisChapitres(BaseItem item)
    {
        var l = new List<Candidat>();
        IReadOnlyList<ChapterInfo> ch;
        try
        {
            ch = _chapitres.GetChapters(item.Id);
        }
        catch (Exception)
        {
            return l;
        }

        var d = Duree(item);
        for (var i = 0; i < ch.Count; i++)
        {
            var nom = ch[i].Name ?? string.Empty;
            var deb = ch[i].StartPositionTicks / (double)TimeSpan.TicksPerSecond;
            var fin = i + 1 < ch.Count ? ch[i + 1].StartPositionTicks / (double)TimeSpan.TicksPerSecond : d;
            string? type = null;
            if (ChapRappel().IsMatch(nom))
            {
                type = "rappel";
            }
            else if (ChapApercu().IsMatch(nom) && deb > d * 0.5)
            {
                type = "apercu";
            }
            else if (ChapIntro().IsMatch(nom) && deb < d * 0.4)
            {
                type = "intro";
            }
            else if (ChapFin().IsMatch(nom) && deb > d * 0.5)
            {
                type = "generique";
            }

            if (type != null && fin > deb)
            {
                l.Add(new Candidat { Type = type, Debut = Math.Round(deb, 2), Fin = Math.Round(fin, 2), Source = "chapitres" });
            }
        }

        return l;
    }

    /* ---------- Sources : bases communautaires gratuites ---------- */

    private async Task<JsonDocument?> LireJson(string url, CancellationToken annulation)
    {
        await _verrouWeb.WaitAsync(annulation).ConfigureAwait(false);
        try
        {
            await Task.Delay(400, annulation).ConfigureAwait(false);   // ~2,5 demandes par seconde au plus
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(12);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "WolfFlix-Jellyfin/0.13");
            using var r = await client.SendAsync(req, annulation).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode)
            {
                return null;
            }

            return JsonDocument.Parse(await r.Content.ReadAsStringAsync(annulation).ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "WolfFlix : {Url} injoignable", url);
            return null;
        }
        finally
        {
            _verrouWeb.Release();
        }
    }

    private static (string? Tmdb, string? Tvdb, string? Imdb, int? Saison, int? Episode, bool Film) Identite(BaseItem item)
    {
        if (item is Episode e && e.Series != null)
        {
            e.Series.TryGetProviderId(MetadataProvider.Tmdb, out var tm);
            e.Series.TryGetProviderId(MetadataProvider.Tvdb, out var tv);
            e.Series.TryGetProviderId(MetadataProvider.Imdb, out var im);
            return (tm, tv, im, e.ParentIndexNumber, e.IndexNumber, false);
        }

        item.TryGetProviderId(MetadataProvider.Tmdb, out var t);
        item.TryGetProviderId(MetadataProvider.Imdb, out var i);
        return (t, null, i, null, null, true);
    }

    private static double? Ms(JsonElement e, string nom)
        => e.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() / 1000.0 : null;

    /// <summary>TheIntroDB (gratuit, sans clé) : intro, rappel, générique, aperçu.</summary>
    private async Task<List<Candidat>?> TheIntroDb(BaseItem item, CancellationToken annulation)
    {
        var id = Identite(item);
        if (!id.Film && (id.Saison == null || id.Episode == null))
        {
            return null;
        }

        string q;
        if (!id.Film && !string.IsNullOrEmpty(id.Tvdb))
        {
            q = "tvdb_id=" + id.Tvdb;
        }
        else if (!string.IsNullOrEmpty(id.Tmdb))
        {
            q = "tmdb_id=" + id.Tmdb;
        }
        else if (!string.IsNullOrEmpty(id.Imdb))
        {
            q = "imdb_id=" + Uri.EscapeDataString(id.Imdb);
        }
        else
        {
            return null;
        }

        if (!id.Film)
        {
            q += "&season=" + id.Saison + "&episode=" + id.Episode;
        }

        var d = Duree(item);
        q += "&duration_ms=" + ((long)(d * 1000)).ToString(CultureInfo.InvariantCulture);
        using var doc = await LireJson("https://api.theintrodb.org/v4/media?" + q, annulation).ConfigureAwait(false);
        if (doc == null)
        {
            return null;
        }

        var l = new List<Candidat>();
        foreach (var (cle, type) in new[] { ("intro", "intro"), ("recap", "rappel"), ("credits", "generique"), ("preview", "apercu") })
        {
            if (!doc.RootElement.TryGetProperty(cle, out var tab) || tab.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var s in tab.EnumerateArray())
            {
                var deb = Ms(s, "start_ms") ?? (type == "intro" || type == "rappel" ? 0 : null);
                var fin = Ms(s, "end_ms") ?? (type is "generique" or "apercu" ? d : null);
                if (deb.HasValue && fin.HasValue && fin > deb)
                {
                    l.Add(new Candidat { Type = type, Debut = Math.Round(deb.Value, 2), Fin = Math.Round(fin.Value, 2), Source = "theintrodb" });
                    break;
                }
            }
        }

        return l;
    }

    /// <summary>SkipDB (gratuit, sans clé, par identifiant IMDb).</summary>
    private async Task<List<Candidat>?> SkipDb(BaseItem item, CancellationToken annulation)
    {
        var id = Identite(item);
        if (string.IsNullOrEmpty(id.Imdb) || (!id.Film && (id.Saison == null || id.Episode == null)))
        {
            return null;
        }

        var q = "imdb_id=" + Uri.EscapeDataString(id.Imdb) + (id.Film ? string.Empty : "&season=" + id.Saison + "&episode=" + id.Episode)
            + "&duration=" + ((long)Duree(item)).ToString(CultureInfo.InvariantCulture);
        using var doc = await LireJson("https://api.skipdb.tv/api/segments?" + q, annulation).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("segments", out var segs) || segs.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var l = new List<Candidat>();
        foreach (var (cle, type) in new[] { ("intro", "intro"), ("recap", "rappel"), ("outro", "generique"), ("credits", "generique"), ("preview", "apercu") })
        {
            if (!segs.TryGetProperty(cle, out var s) || s.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (s.TryGetProperty("match", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() == "out-of-range")
            {
                continue;
            }

            var deb = Ms(s, "start_ms");
            var fin = Ms(s, "end_ms");
            if (deb.HasValue && fin.HasValue && fin > deb && !l.Any(x => x.Type == type))
            {
                l.Add(new Candidat { Type = type, Debut = Math.Round(deb.Value, 2), Fin = Math.Round(fin.Value, 2), Source = "skipdb" });
            }
        }

        return l;
    }

    /* ---------- Source : images de fin (films) ---------- */

    [GeneratedRegex(@"pblack:(\d+).*?\bt:([\d.]+)")]
    private static partial Regex LigneNoir();

    /// <summary>Générique sur fond noir : depuis quand les images restent presque noires jusqu'au bout.</summary>
    private async Task<Candidat?> GeneriqueParImages(BaseItem item, CancellationToken annulation)
    {
        var ffmpeg = _encodeur.EncoderPath;
        var d = Duree(item);
        if (string.IsNullOrEmpty(ffmpeg) || d < 1200)
        {
            return null;
        }

        var debut = Math.Max(d * 0.6, d - 720);
        var psi = new ProcessStartInfo { FileName = ffmpeg, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var x in new[]
        {
            "-nostdin", "-hide_banner", "-skip_frame", "nokey", "-ss", debut.ToString("0.###", CultureInfo.InvariantCulture), "-i", item.Path,
            "-an", "-sn", "-dn", "-vf", "scale=160:-2,blackframe=amount=0:threshold=32", "-f", "null", "-"
        })
        {
            psi.ArgumentList.Add(x);
        }

        using var p = Process.Start(psi);
        if (p == null)
        {
            return null;
        }

        try
        {
            p.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception)
        {
            // pas permis
        }

        using var limite = CancellationTokenSource.CreateLinkedTokenSource(annulation);
        limite.CancelAfter(TimeSpan.FromMinutes(4));
        var points = new List<(double T, bool Noir)>();
        try
        {
            var sortie = p.StandardOutput.ReadToEndAsync(limite.Token);
            string? ligne;
            while ((ligne = await p.StandardError.ReadLineAsync(limite.Token).ConfigureAwait(false)) != null)
            {
                var m = LigneNoir().Match(ligne);
                if (m.Success)
                {
                    points.Add((debut + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) >= 85));
                }
            }

            await p.WaitForExitAsync(limite.Token).ConfigureAwait(false);
            await sortie.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!annulation.IsCancellationRequested)
        {
            try
            {
                p.Kill(true);
            }
            catch (Exception)
            {
                // déjà fini
            }

            return null;
        }

        return CreditsNoirs(points, d);
    }

    /// <summary>Le plus tôt possible tel que, de là jusqu'à la fin, au moins 85 % des images soient noires.</summary>
    public static Candidat? CreditsNoirs(List<(double T, bool Noir)> points, double duree)
    {
        if (points.Count < 10 || duree - points[^1].T > 20)
        {
            return null;
        }

        var noirs = 0;
        int? debut = null;
        for (var i = points.Count - 1; i >= 0; i--)
        {
            noirs += points[i].Noir ? 1 : 0;
            var total = points.Count - i;
            if (points[i].Noir && (double)noirs / total >= 0.85)
            {
                debut = i;
            }
            else if ((double)noirs / total < 0.6)
            {
                break;
            }
        }

        if (debut == null)
        {
            return null;
        }

        var t = points[debut.Value].T;
        return duree - t >= 30 ? new Candidat { Type = "generique", Debut = Math.Round(t, 2), Fin = Math.Round(duree, 2), Source = "images" } : null;
    }

    /* ---------- Source : empreinte audio (saisons) ---------- */

    private async Task AnalyserSaison(List<Episode> liste, CancellationToken annulation)
    {
        var intros = new Dictionary<Guid, uint[]>();
        var fins = new Dictionary<Guid, uint[]>();
        var debutsFin = new Dictionary<Guid, double>();
        foreach (var e in liste)
        {
            var d = Duree(e);
            var lgIntro = Math.Min(600, d * 0.35);
            var lgFin = Math.Min(420, d * 0.3);
            intros[e.Id] = await Empreinte(e, 0, lgIntro, annulation).ConfigureAwait(false);
            debutsFin[e.Id] = d - lgFin;
            fins[e.Id] = await Empreinte(e, d - lgFin, lgFin, annulation).ConfigureAwait(false);
        }

        foreach (var (a, i) in liste.Select((x, i) => (x, i)))
        {
            Candidat? intro = null, fin = null;
            foreach (var j in new[] { i + 1, i - 1, i + 2, i - 2, i + 3 })
            {
                if (j < 0 || j >= liste.Count)
                {
                    continue;
                }

                var b = liste[j];
                if (intro == null)
                {
                    var m = Comparer(intros[a.Id], intros[b.Id], 15, 150);
                    if (m != null)
                    {
                        var deb = m.Value.A.Item1 < 5 ? 0 : m.Value.A.Item1;
                        intro = new Candidat { Type = "intro", Debut = Math.Round(deb, 2), Fin = Math.Round(m.Value.A.Item2, 2), Source = "empreinte" };
                    }
                }

                if (fin == null)
                {
                    var m = Comparer(fins[a.Id], fins[b.Id], 15, 400);
                    if (m != null)
                    {
                        var d = Duree(a);
                        var deb = debutsFin[a.Id] + m.Value.A.Item1;
                        var f = debutsFin[a.Id] + m.Value.A.Item2;
                        fin = new Candidat { Type = "generique", Debut = Math.Round(deb, 2), Fin = Math.Round(d - f < 25 ? d : f, 2), Source = "empreinte" };
                    }
                }

                if (intro != null && fin != null)
                {
                    break;
                }
            }

            var fiche = Fiche(a, true);
            var nouveaux = new List<Candidat>();
            if (intro != null)
            {
                nouveaux.Add(intro);
            }

            if (fin != null)
            {
                nouveaux.Add(fin);
            }

            Remplacer(fiche, "empreinte", nouveaux);
            fiche.Empreinte = true;
        }
    }

    /// <summary>Plus longue suite commune (même musique) entre deux empreintes, en secondes dans chacune.</summary>
    public static ((double, double) A, (double, double) B)? Comparer(uint[] a, uint[] b, double minSec, double maxSec)
    {
        if (a.Length < 50 || b.Length < 50)
        {
            return null;
        }

        var positions = new Dictionary<uint, List<int>>();
        for (var j = 0; j < b.Length; j++)
        {
            if (!positions.TryGetValue(b[j], out var l))
            {
                positions[b[j]] = l = new List<int>();
            }

            if (l.Count < 8)
            {
                l.Add(j);
            }
        }

        var decalages = new HashSet<int>();
        for (var i = 0; i < a.Length; i++)
        {
            if (positions.TryGetValue(a[i], out var l))
            {
                foreach (var j in l)
                {
                    decalages.Add(j - i);
                }
            }
        }

        var minPts = (int)(minSec / Point);
        var maxPts = (int)(maxSec / Point);
        var trou = (int)(3.5 / Point);
        (int Debut, int Fin, int Dec)? meilleur = null;
        foreach (var dec in decalages)
        {
            var i0 = Math.Max(0, -dec);
            var i1 = Math.Min(a.Length, b.Length - dec);
            var debut = -1;
            var dernier = -1;
            for (var i = i0; i <= i1; i++)
            {
                var bon = i < i1 && BitOperations.PopCount(a[i] ^ b[i + dec]) <= 6;
                if (bon)
                {
                    if (debut < 0)
                    {
                        debut = i;
                    }

                    dernier = i;
                }
                else if (debut >= 0 && (i == i1 || i - dernier > trou))
                {
                    var lg = dernier - debut;
                    if (lg >= minPts && lg <= maxPts && (meilleur == null || lg > meilleur.Value.Fin - meilleur.Value.Debut) && Varie(a, debut, dernier))
                    {
                        meilleur = (debut, dernier, dec);
                    }

                    debut = -1;
                }
            }
        }

        if (meilleur == null)
        {
            return null;
        }

        var m = meilleur.Value;
        return ((m.Debut * Point, m.Fin * Point), ((m.Debut + m.Dec) * Point, (m.Fin + m.Dec) * Point));
    }

    /// <summary>Un silence commun n'est pas une musique : il faut des empreintes variées.</summary>
    private static bool Varie(uint[] a, int debut, int fin)
    {
        var vus = new HashSet<uint>();
        for (var i = debut; i <= fin; i++)
        {
            vus.Add(a[i]);
        }

        return vus.Count >= (fin - debut) / 4;
    }

    private async Task<uint[]> Empreinte(BaseItem item, double debut, double duree, CancellationToken annulation)
    {
        var ffmpeg = _encodeur.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg) || duree < 20)
        {
            return Array.Empty<uint>();
        }

        // Piste française de préférence (même musique quel que soit l'ordre des pistes d'un épisode à l'autre)
        var audios = item.GetMediaStreams().Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
        var piste = audios.FirstOrDefault(s => s.Language is "fre" or "fra" or "fr") ?? audios.FirstOrDefault(s => s.IsDefault) ?? audios.FirstOrDefault();
        if (piste == null)
        {
            return Array.Empty<uint>();
        }

        var psi = new ProcessStartInfo { FileName = ffmpeg, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var x in new[]
        {
            "-nostdin", "-v", "error", "-ss", Math.Max(0, debut).ToString("0.###", CultureInfo.InvariantCulture), "-t", duree.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", item.Path, "-map", "0:" + piste.Index.ToString(CultureInfo.InvariantCulture), "-vn", "-sn", "-dn", "-ac", "2",
            "-f", "chromaprint", "-fp_format", "raw", "pipe:1"
        })
        {
            psi.ArgumentList.Add(x);
        }

        using var p = Process.Start(psi);
        if (p == null)
        {
            return Array.Empty<uint>();
        }

        try
        {
            p.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception)
        {
            // pas permis : tant pis
        }

        using var limite = CancellationTokenSource.CreateLinkedTokenSource(annulation);
        limite.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            using var ms = new MemoryStream();
            var erreurs = p.StandardError.ReadToEndAsync(limite.Token);
            await p.StandardOutput.BaseStream.CopyToAsync(ms, limite.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(limite.Token).ConfigureAwait(false);
            var b = ms.ToArray();
            if (b.Length < 16)
            {
                _log.LogDebug("WolfFlix : empreinte vide pour {Nom} : {Erreurs}", item.Name, await erreurs.ConfigureAwait(false));
                return Array.Empty<uint>();
            }

            var r = new uint[b.Length / 4];
            Buffer.BlockCopy(b, 0, r, 0, r.Length * 4);
            return r;
        }
        catch (OperationCanceledException) when (!annulation.IsCancellationRequested)
        {
            try
            {
                p.Kill(true);
            }
            catch (Exception)
            {
                // déjà fini
            }

            return Array.Empty<uint>();
        }
    }
}

/// <summary>Donne à Jellyfin les intros et génériques trouvés par WolfFlix (séries et films).</summary>
public sealed class FournisseurSegments : IMediaSegmentProvider
{
    private readonly Generiques _generiques;
    private readonly ILibraryManager _bibliotheque;

    public FournisseurSegments(Generiques generiques, ILibraryManager bibliotheque)
    {
        _generiques = generiques;
        _bibliotheque = bibliotheque;
    }

    public string Name => "WolfFlix";

    public Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        var item = _bibliotheque.GetItemById(request.ItemId);
        var s = item == null ? null : _generiques.Segments(item);
        // Pas encore analysé : on garde ce que Jellyfin connaît déjà
        return Task.FromResult(s ?? request.ExistingSegments);
    }

    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Episode || item is Movie);

    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        _generiques.Oublier(itemId);
        return Task.CompletedTask;
    }
}
