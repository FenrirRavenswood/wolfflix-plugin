using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Intro et générique trouvés pour un épisode (secondes).</summary>
public sealed class SegmentsEpisode
{
    public long Taille { get; set; }

    public DateTime Modifie { get; set; }

    public DateTime Analyse { get; set; }

    public double? IntroDebut { get; set; }

    public double? IntroFin { get; set; }

    public double? GeneriqueDebut { get; set; }

    public double? GeneriqueFin { get; set; }

    /// <summary>Corrigé à la main par l'administrateur : jamais remplacé par une nouvelle analyse.</summary>
    public bool Manuel { get; set; }
}

/// <summary>
/// Détection des intros et des génériques de fin des séries, par empreinte audio (Chromaprint, inclus dans
/// le ffmpeg de Jellyfin) : la même musique d'ouverture ou de fin revient d'un épisode à l'autre d'une saison.
/// Les résultats sont donnés à Jellyfin comme « segments » (bouton « Passer l'intro » du lecteur).
/// </summary>
public sealed class Generiques
{
    /// <summary>Durée d'un point d'empreinte Chromaprint (secondes).</summary>
    private const double Point = 0.1238;

    private readonly ILibraryManager _bibliotheque;
    private readonly IMediaEncoder _encodeur;
    private readonly ILogger<Generiques> _log;
    private readonly ConcurrentDictionary<string, SegmentsEpisode> _donnees = new();
    private readonly object _verrouFichier = new();
    private bool _charge;

    public Generiques(ILibraryManager bibliotheque, IMediaEncoder encodeur, ILogger<Generiques> log)
    {
        _bibliotheque = bibliotheque;
        _encodeur = encodeur;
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
            return Path.Combine(d, "generiques.json");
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
                    var d = JsonSerializer.Deserialize<Dictionary<string, SegmentsEpisode>>(File.ReadAllText(Chemin));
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
                _log.LogWarning(e, "WolfFlix : generiques.json illisible");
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
                File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, SegmentsEpisode>(_donnees)));
                File.Move(tmp, Chemin, true);
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "WolfFlix : impossible d'enregistrer generiques.json");
            }
        }
    }

    private static string Cle(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Résultat connu et encore valable (le fichier n'a pas changé) pour cet épisode.</summary>
    public SegmentsEpisode? Lire(BaseItem item)
    {
        Charger();
        if (!_donnees.TryGetValue(Cle(item.Id), out var s))
        {
            return null;
        }

        return s.Manuel || (s.Taille == (item.Size ?? 0) && Math.Abs((s.Modifie - item.DateModified).TotalSeconds) < 2) ? s : null;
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
        Charger();
        _donnees[Cle(item.Id)] = new SegmentsEpisode
        {
            Taille = item.Size ?? 0,
            Modifie = item.DateModified,
            Analyse = DateTime.UtcNow,
            IntroDebut = introDebut,
            IntroFin = introFin,
            GeneriqueDebut = genDebut,
            GeneriqueFin = genFin,
            Manuel = true
        };
        Enregistrer();
    }

    public (int Episodes, int Intros, int Generiques) Compter()
    {
        Charger();
        var v = _donnees.Values.ToList();
        return (v.Count, v.Count(x => x.IntroFin.HasValue), v.Count(x => x.GeneriqueDebut.HasValue));
    }

    /// <summary>Segments à donner à Jellyfin pour un épisode (null = pas encore analysé).</summary>
    public IReadOnlyList<MediaSegmentDto>? Segments(BaseItem item)
    {
        var s = Lire(item);
        if (s == null)
        {
            return null;
        }

        var l = new List<MediaSegmentDto>();
        if (s.IntroDebut.HasValue && s.IntroFin.HasValue)
        {
            l.Add(new MediaSegmentDto { ItemId = item.Id, Type = MediaSegmentType.Intro, StartTicks = Ticks(s.IntroDebut.Value), EndTicks = Ticks(s.IntroFin.Value) });
        }

        if (s.GeneriqueDebut.HasValue && s.GeneriqueFin.HasValue)
        {
            l.Add(new MediaSegmentDto { ItemId = item.Id, Type = MediaSegmentType.Outro, StartTicks = Ticks(s.GeneriqueDebut.Value), EndTicks = Ticks(s.GeneriqueFin.Value) });
        }

        return l;
    }

    private static long Ticks(double secondes) => (long)(secondes * TimeSpan.TicksPerSecond);

    /// <summary>Analyse les saisons pas encore faites ; s'arrête au bout de <paramref name="duree"/>.</summary>
    public async Task<List<BaseItem>> ToutAnalyser(IProgress<double> progres, TimeSpan duree, CancellationToken annulation)
    {
        Charger();
        var faits = new List<BaseItem>();
        if (EnCours)
        {
            return faits;
        }

        EnCours = true;
        var debut = DateTime.UtcNow;
        try
        {
            var episodes = _bibliotheque.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false
            }).OfType<Episode>().Where(e => !string.IsNullOrEmpty(e.Path) && File.Exists(e.Path) && (e.RunTimeTicks ?? 0) > TimeSpan.FromMinutes(5).Ticks).ToList();

            var saisons = episodes.GroupBy(e => e.SeasonId != Guid.Empty ? e.SeasonId : e.ParentId)
                .Where(g => g.Count() >= 2 && g.Any(e => Lire(e) == null))
                .ToList();
            var n = 0;
            foreach (var saison in saisons)
            {
                annulation.ThrowIfCancellationRequested();
                if (DateTime.UtcNow - debut > duree)
                {
                    _log.LogInformation("WolfFlix : analyse des génériques arrêtée (temps écoulé), reprise à la prochaine tâche");
                    break;
                }

                var liste = saison.OrderBy(e => e.IndexNumber ?? 0).ToList();
                Etape = (liste[0].SeriesName ?? string.Empty) + " — saison " + (liste[0].ParentIndexNumber ?? 0);
                try
                {
                    await AnalyserSaison(liste, annulation).ConfigureAwait(false);
                    faits.AddRange(liste);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "WolfFlix : analyse des génériques impossible pour {Saison}", Etape);
                }

                n++;
                progres.Report(100.0 * n / Math.Max(1, saisons.Count));
                Enregistrer();
            }
        }
        finally
        {
            EnCours = false;
            Etape = string.Empty;
        }

        return faits;
    }

    private async Task AnalyserSaison(List<Episode> liste, CancellationToken annulation)
    {
        var intros = new Dictionary<Guid, uint[]>();
        var fins = new Dictionary<Guid, uint[]>();
        var debutsFin = new Dictionary<Guid, double>();
        foreach (var e in liste)
        {
            var d = (e.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
            var lgIntro = Math.Min(600, d * 0.35);
            var lgFin = Math.Min(420, d * 0.3);
            intros[e.Id] = await Empreinte(e, 0, lgIntro, annulation).ConfigureAwait(false);
            debutsFin[e.Id] = d - lgFin;
            fins[e.Id] = await Empreinte(e, d - lgFin, lgFin, annulation).ConfigureAwait(false);
        }

        // Chaque épisode est comparé à ses voisins : le premier qui partage la même musique donne la réponse
        var res = liste.ToDictionary(e => e.Id, _ => (Intro: ((double, double)?)null, Fin: ((double, double)?)null));
        for (var i = 0; i < liste.Count; i++)
        {
            var a = liste[i];
            foreach (var j in new[] { i + 1, i - 1, i + 2, i - 2, i + 3 })
            {
                if (j < 0 || j >= liste.Count)
                {
                    continue;
                }

                var b = liste[j];
                if (res[a.Id].Intro == null)
                {
                    var m = Comparer(intros[a.Id], intros[b.Id], 15, 150);
                    if (m != null)
                    {
                        res[a.Id] = (Intro: ((double, double)?)m.Value.A, Fin: res[a.Id].Fin);
                    }
                }

                if (res[a.Id].Fin == null)
                {
                    var m = Comparer(fins[a.Id], fins[b.Id], 15, 400);
                    if (m != null)
                    {
                        res[a.Id] = (Intro: res[a.Id].Intro, Fin: ((double, double)?)(debutsFin[a.Id] + m.Value.A.Item1, debutsFin[a.Id] + m.Value.A.Item2));
                    }
                }

                if (res[a.Id].Intro != null && res[a.Id].Fin != null)
                {
                    break;
                }
            }
        }

        foreach (var e in liste)
        {
            var ancien = Lire(e);
            if (ancien != null && ancien.Manuel)
            {
                continue;
            }

            var d = (e.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
            var r = res[e.Id];
            var s = new SegmentsEpisode { Taille = e.Size ?? 0, Modifie = e.DateModified, Analyse = DateTime.UtcNow };
            if (r.Intro != null)
            {
                // Une intro qui commence dans les 5 premières secondes part du tout début
                s.IntroDebut = r.Intro.Value.Item1 < 5 ? 0 : Math.Round(r.Intro.Value.Item1, 2);
                s.IntroFin = Math.Round(r.Intro.Value.Item2, 2);
            }

            if (r.Fin != null)
            {
                s.GeneriqueDebut = Math.Round(r.Fin.Value.Item1, 2);
                // Générique qui va presque jusqu'au bout : il finit avec l'épisode
                s.GeneriqueFin = d - r.Fin.Value.Item2 < 25 ? Math.Round(d, 2) : Math.Round(r.Fin.Value.Item2, 2);
            }

            _donnees[Cle(e.Id)] = s;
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

/// <summary>Donne à Jellyfin les intros et génériques trouvés par WolfFlix.</summary>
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

    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Episode);

    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        _generiques.Oublier(itemId);
        return Task.CompletedTask;
    }
}
